using System.Text.Json;
using System.Text.Json.Serialization;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #165: reviewer routing for one run, over <c>Review:Reviewers</c>: each category or path route replaces the instance's
/// route of the same key, and <see cref="ChainFallback"/> replaces the instance's when set. Limits and the prefix warm-up stay the
/// instance's.
/// </summary>
public sealed class ReviewRunReviewerOverrides
{
    public Dictionary<string, ReviewModelRouteSettings> Categories { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, ReviewModelRouteSettings> Paths { get; set; } = new(StringComparer.Ordinal);

    public string? ChainFallback { get; set; }

    public bool IsEmpty => Categories.Count == 0 && Paths.Count == 0 && string.IsNullOrWhiteSpace(ChainFallback);
}

/// <summary>
/// GitHub #165: a run's own layers outside <c>Review:Policy</c>, stored on the run (<c>ReviewRuns.RunOverrides</c>) and applied to
/// that run alone: the check set (another instance checks folder in place of <c>Review:InstanceChecksPath</c>, and/or only the
/// listed check ids), one decision chain and one completion chain for every step of that family (in place of the step's own or
/// its workflow node's), and reviewer routing over <c>Review:Reviewers</c>. An eval variant sets them; every other run has none.
/// </summary>
public sealed record ReviewRunOverrides
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ActivationEval { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReviewActivationSourcePin? ActivationSourcePin { get; init; }

    public string? ChecksFolder { get; init; }

    public IReadOnlyList<string>? CheckIds { get; init; }

    public string? DecisionChain { get; init; }

    public string? CompletionChain { get; init; }

    public ReviewRunReviewerOverrides? Reviewers { get; init; }

    /// <summary>GitHub #172: the context plan's mode for this run (<c>off</c>, <c>rules</c>, <c>model</c>) over <c>Review:ContextPlan:Mode</c>.</summary>
    public string? ContextPlanMode { get; init; }

    /// <summary>GitHub #275: the per-group prefetch's mode for this run (<c>off</c>, <c>rules</c>, <c>model</c>) over <c>Review:ContextPlan:Prefetch:Mode</c>.</summary>
    public string? ContextPrefetchMode { get; init; }

    /// <summary>GitHub #275: each group's prefetch budget for this run (tokens) over <c>Review:ContextPlan:Prefetch:GroupTokenBudget</c>.</summary>
    public int? ContextPrefetchGroupTokens { get; init; }

    /// <summary>GitHub #275: the pull requests before a file is prefetched by rule, over <c>Review:ContextPlan:Prefetch:MinPullRequests</c>.</summary>
    public int? ContextPrefetchMinPullRequests { get; init; }

    /// <summary>GitHub #275: <c>auto</c>, <c>group</c> or <c>shared</c>, over <c>Review:ContextPlan:Prefetch:Placement</c>.</summary>
    public string? ContextPrefetchPlacement { get; init; }

    /// <summary>GitHub #275 follow-up: <c>opened</c> or <c>used</c>, over <c>Review:ContextPlan:Prefetch:Evidence</c>.</summary>
    public string? ContextPrefetchEvidence { get; init; }

    /// <summary>GitHub #275 follow-up: the most files prefetched for one group, over <c>Review:ContextPlan:Prefetch:MaxItemsPerGroup</c>.</summary>
    public int? ContextPrefetchMaxItemsPerGroup { get; init; }

    /// <summary>GitHub #275: the context plan's shared budget for this run (tokens) over <c>Review:ContextPlan:SharedTokenBudget</c>.</summary>
    public int? ContextPlanSharedTokens { get; init; }

    /// <summary>
    /// GitHub #173: the transport every reviewer group of this run uses (<c>cli</c>, <c>api</c> or <c>delegation</c>), ahead of the
    /// group, repo, tier and instance transports (<c>Review:Agents</c>), so an eval can run the same groups on <c>cli</c> and on <c>api</c>.
    /// </summary>
    public string? ReviewerTransport { get; init; }

    /// <summary>
    /// GitHub #173 follow-up: the <c>api</c> reviewers' tool-loop mode for this run (<c>off</c>: single shot, <c>plan</c>: the tool loop
    /// when the context plan says the pack is insufficient, <c>on</c>: every call), over <c>Review:Agents:Api:ToolLoop</c>, so an eval can
    /// repeat the CLI, API single-shot and API tool-loop A/B.
    /// </summary>
    public string? ReviewerToolLoop { get; init; }

    /// <summary>
    /// GitHub #270: this run's reviewer session mode (<c>per-group</c>, <c>shared</c> or, GitHub #342, <c>fork</c>), over
    /// <c>Review:Reviewers:Session</c>, so an eval can A/B one resumed CLI session for the groups, forks of one base session and one call
    /// per group.
    /// </summary>
    public string? ReviewerSession { get; init; }

    /// <summary>
    /// GitHub #174: candidate layer bundles for this run: an org, team or facet layer read from another ref, commit, repo or folder,
    /// so an eval compares a layer change with the current layer before it is merged.
    /// </summary>
    public IReadOnlyList<Layers.ReviewBundleOverride>? Bundles { get; init; }

    /// <summary>GitHub #175: the team and facets this run's layers use, over what Antiphon picks (the run request's own win over these).</summary>
    public Layers.ReviewLayerSelection? LayerSelection { get; init; }

    /// <summary>
    /// GitHub #192: candidate files written into this run's layers as if merged (a learn proposal's patch, its A/B candidate), at intake and
    /// whenever the run reads its bundles again.
    /// </summary>
    public IReadOnlyList<Layers.ReviewLayerFileOverride>? Files { get; init; }

    /// <summary>
    /// GitHub #210: check ids a dry run (<c>POST /api/review-runs</c> with <c>dryRun: true</c> and <c>enableChecks</c>) force-enables:
    /// each is <c>active</c> for this run whatever its status (shadow, candidate, retired), so one PR can try a check without editing a
    /// layer. Selection still applies its triggers and its <c>applies</c> question, as for any active check.
    /// </summary>
    public IReadOnlyList<string>? EnableChecks { get; init; }

    /// <summary>
    /// GitHub #294: workflow node ids whose model calls run with <c>refresh</c> whatever the run's <c>modelCache</c>, so an eval re-samples
    /// only those nodes (<c>reviewer</c>) and every other node keeps replaying from the cache.
    /// </summary>
    public IReadOnlyList<string>? ModelCacheRefresh { get; init; }

    public bool IsEmpty => !ActivationEval && ActivationSourcePin is null && string.IsNullOrWhiteSpace(ChecksFolder) && CheckIds is not { Count: > 0 } && string.IsNullOrWhiteSpace(DecisionChain)
        && string.IsNullOrWhiteSpace(CompletionChain) && Reviewers is not { IsEmpty: false } && string.IsNullOrWhiteSpace(ContextPlanMode)
        && string.IsNullOrWhiteSpace(ContextPrefetchMode) && ContextPrefetchGroupTokens is null && ContextPrefetchMinPullRequests is null
        && string.IsNullOrWhiteSpace(ContextPrefetchPlacement) && string.IsNullOrWhiteSpace(ContextPrefetchEvidence)
        && ContextPrefetchMaxItemsPerGroup is null && ContextPlanSharedTokens is null
        && string.IsNullOrWhiteSpace(ReviewerTransport) && string.IsNullOrWhiteSpace(ReviewerToolLoop) && string.IsNullOrWhiteSpace(ReviewerSession) && Bundles is not { Count: > 0 }
        && LayerSelection is not { IsEmpty: false }
        && Files is not { Count: > 0 } && EnableChecks is not { Count: > 0 } && ModelCacheRefresh is not { Count: > 0 };

    public string ToJson() => JsonSerializer.Serialize(this, ReviewWalk.Json);

    /// <summary>The overrides stored on a run, or null for none (and for a stored value that no longer reads).</summary>
    public static ReviewRunOverrides? Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            return JsonSerializer.Deserialize<ReviewRunOverrides>(json, ReviewWalk.Json) is { IsEmpty: false } overrides ? overrides : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The chain a step of <paramref name="decision"/> family runs: this run's chain for the family when set, else <paramref name="resolved"/>.</summary>
    public string ChainFor(bool decision, string resolved) =>
        (decision ? DecisionChain : CompletionChain) is { } chain && !string.IsNullOrWhiteSpace(chain) ? chain.Trim() : resolved;

    /// <summary>
    /// The check set limited to <see cref="CheckIds"/> (case-insensitive); an id the catalogue lacks is reported as a problem. GitHub #179:
    /// a check a guard locks stays in the set even when the list leaves it out (a run's own list cannot disable it), with a decision.
    /// </summary>
    public ReviewCheckSet Apply(ReviewCheckSet set, Layers.ReviewGuardSet? guards = null)
    {
        set = Enable(set);
        if (CheckIds is not { Count: > 0 } ids)
            return string.IsNullOrWhiteSpace(ChecksFolder) ? set : set with { Sources = $"{set.Sources}; run checks folder" };
        var wanted = ids.Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var kept = set.Checks.Where(c => wanted.Contains(c.Id, StringComparer.OrdinalIgnoreCase)).ToList();
        var locked = Layers.ReviewGuardEnforcement.LockedOutOf(guards, set.Checks.Where(c => c.IsActive && !kept.Contains(c)));
        kept.AddRange(locked.Select(l => l.Check));
        var missing = wanted.Where(id => !set.Checks.Any(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase))).ToList();
        var problems = missing.Count == 0 ? set.Problems
            : [.. set.Problems, $"Run check set: {string.Join(", ", missing)} not in the catalogue."];
        var decisions = locked.Select(l => Layers.ReviewGuardDecision.Of(l.Rule, Layers.ReviewGuardSet.RunLayer, l.Check.Id, "leave out",
            Layers.ReviewGuardDecision.Refused, $"run: the run's check set leaves out {l.Check.Id}, which is locked by {l.Rule.Layer} ({l.Rule.Describe()}); "
            + "the run reviews it anyway.")).ToList();
        return new ReviewCheckSet(kept.OrderBy(c => c.Id, StringComparer.Ordinal).ToList(),
            $"{set.Sources}; run check set {kept.Count} of {set.Checks.Count}", problems) { Guards = [.. set.Guards, .. decisions] };
    }

    /// <summary>
    /// GitHub #210: the check set with each of <see cref="EnableChecks"/> made <c>active</c> for this run (named in the set's sources); an
    /// id the catalogue lacks is reported as a problem.
    /// </summary>
    internal ReviewCheckSet Enable(ReviewCheckSet set)
    {
        if (EnableChecks is not { Count: > 0 } enable)
            return set;
        var wanted = enable.Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var enabled = new List<string>();
        var checks = set.Checks.Select(c =>
        {
            if (!wanted.Contains(c.Id, StringComparer.OrdinalIgnoreCase))
                return c;
            enabled.Add(c.IsActive ? c.Id : $"{c.Id} (was {c.Status})");
            return c.IsActive ? c : c with { Status = "active" };
        }).ToList();
        var missing = wanted.Where(id => !set.Checks.Any(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase))).ToList();
        return set with
        {
            Checks = checks,
            Sources = enabled.Count == 0 ? set.Sources : $"{set.Sources}; run enables {string.Join(", ", enabled)}",
            Problems = missing.Count == 0 ? set.Problems : [.. set.Problems, $"Run enableChecks: {string.Join(", ", missing)} not in the catalogue."],
        };
    }

    /// <summary><paramref name="instance"/> with this run's reviewer routes laid over it; the instance object itself when there are none.</summary>
    public ReviewReviewerSettings ReviewersOver(ReviewReviewerSettings? instance)
    {
        instance ??= new ReviewReviewerSettings();
        if (Reviewers is not { IsEmpty: false } own)
            return instance;
        var merged = new ReviewReviewerSettings
        {
            Categories = new(instance.Categories, StringComparer.OrdinalIgnoreCase),
            Paths = new(instance.Paths, StringComparer.Ordinal),
            ChainFallback = string.IsNullOrWhiteSpace(own.ChainFallback) ? instance.ChainFallback : own.ChainFallback.Trim(),
            PrefixWarmup = instance.PrefixWarmup,
            PrefixWarmupMaxWaitSeconds = instance.PrefixWarmupMaxWaitSeconds,
            PrefixAsSystemPrompt = instance.PrefixAsSystemPrompt,
            CacheAffinity = instance.CacheAffinity,
            CacheAffinityHeader = instance.CacheAffinityHeader,
            Limits = instance.Limits,
            Session = instance.Session,
            FreshSessionForOwn = instance.FreshSessionForOwn,
            ForkMaxBaseAgeSeconds = instance.ForkMaxBaseAgeSeconds,
        };
        foreach (var (key, route) in own.Categories)
            merged.Categories[key] = route;
        foreach (var (key, route) in own.Paths)
            merged.Paths[key] = route;
        return merged;
    }
}

/// <summary>
/// GitHub #165: the eval labels (and the variant's run overrides) a case run is created with. GitHub #206: and the case file's text and
/// content hash as the eval started, which the eval is scored against.
/// </summary>
public sealed record ReviewRunEvalLabel(string EvalId, string Suite, string Case, string? Variant, int Repeat, ReviewRunOverrides? Overrides = null,
    string? CaseSnapshot = null, string? CaseHash = null);
