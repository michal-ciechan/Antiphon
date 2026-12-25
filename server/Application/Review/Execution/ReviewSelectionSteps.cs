using System.Security.Cryptography;
using System.Text;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileSystemGlobbing;
using Microsoft.Extensions.Options;
using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Application.Review.Execution;

/// <summary>One candidate check as select recorded it (design 4.4 step 4: selected and rejected are both stored).</summary>
/// <summary>A candidate check and the selection's verdict; <see cref="Layer"/> is seed, instance or repo (GitHub #73).</summary>
public sealed record CheckSelection(string Id, string Title, string Category, ReviewSeverity Severity, double? Probability, bool Selected, string Reason,
    string? Layer = null, string? DerivedFrom = null)
{
    /// <summary>
    /// GitHub #210: the check has <c>status: shadow</c>. A shadow check is never <see cref="Selected"/> (so nothing that reads the
    /// selection, from grouping the real review to the approval rationale, sees it); <see cref="ShadowSelected"/> says whether it
    /// is reviewed in shadow.
    /// </summary>
    public bool Shadow { get; init; }

    /// <summary>GitHub #210: a shadow check selected for a shadow review: its findings are recorded, never posted or counted.</summary>
    public bool ShadowSelected { get; init; }

    /// <summary>
    /// GitHub #389: selected as the coverage fallback (<c>Review:Policy:Coverage:FallbackCheck</c>): an incremental round that still
    /// needed a review picked no check, so this one reviews it on the fallback tier instead of a person approving it.
    /// </summary>
    public bool Fallback { get; init; }
}

public sealed record SelectOutput(string Sources, IReadOnlyList<string> Problems, IReadOnlyList<CheckSelection> Candidates)
{
    public IReadOnlyList<string> Selected => Candidates.Where(c => c.Selected).Select(c => c.Id).ToList();

    /// <summary>GitHub #210: the shadow checks selected for a shadow review.</summary>
    public IReadOnlyList<string> ShadowSelected => Candidates.Where(c => c.ShadowSelected).Select(c => c.Id).ToList();
}

public sealed record GroupOutput(IReadOnlyList<ReviewGroup> Groups)
{
    public ReviewPackContextMode PackMode { get; init; }
    public int? PackBudgetTokens { get; init; }

    /// <summary>GitHub #210: the keys of the groups that review shadow checks only (their findings are never posted or counted).</summary>
    public IReadOnlySet<string> ShadowKeys() => Groups.Where(g => g.Shadow).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
}

public sealed record PackRef(string Group, string Hash, int Tokens)
{
    public IReadOnlyList<ReviewPromptSpan>? Spans { get; init; }
    public IReadOnlyList<ReviewSelectedUnit>? Units { get; init; }
}

public sealed record PacksOutput(string PrefixHash, IReadOnlyList<PackRef> Packs, int LedgerIncluded, int LedgerExcluded)
{
    /// <summary>GitHub #72: the hash of the reviewer instructions section in every pack, and its layers; null without one.</summary>
    public string? InstructionsHash { get; init; }

    public IReadOnlyList<string> InstructionLayers { get; init; } = [];
    public ReviewPackContextMode Mode { get; init; }

    /// <summary>GitHub #161: per file class, how many changed files the shared diff holds in full, as hunk headers, or summarised.</summary>
    public IReadOnlyList<ReviewPackDiffClass> DiffClasses { get; init; } = [];

    /// <summary>
    /// GitHub #176: the layers' anchored patches of the reviewer brief that apply cleanly, in layer order: every reviewer of the
    /// iteration gets the brief with them (null: the built-in brief).
    /// </summary>
    public IReadOnlyList<ReviewPromptPatch>? BriefPatches { get; init; }

    /// <summary>GitHub #176: the prompt patch conflicts the step met (the run used the last good prompt for each); null for none.</summary>
    public IReadOnlyList<string>? PromptConflicts { get; init; }

    /// <summary>
    /// GitHub #172 follow-up: the context plan's shared section in the shared prefix (tokens, four characters a token), which every
    /// group's pack carries; null when no plan ran.
    /// </summary>
    public int? ContextPlanTokens { get; init; }

    /// <summary>
    /// GitHub #173 follow-up: whether the packs hold the changed production files and the callers and consumers of the changed code, as
    /// the context plan placed them; the <c>api</c> reviewers' tool loop turns on per call from it. Null when no plan ran.
    /// </summary>
    public ReviewPackCoverage? Coverage { get; init; }

    /// <summary>
    /// GitHub #222: the dependency-graph section in the shared prefix (resolved versions, shared ranges, diamond splits), which the
    /// verifier reads again. Null when the pull request changes no dependency manifest.
    /// </summary>
    public string? DependencyGraph { get; init; }

    /// <summary>
    /// GitHub #232: the first-party packages the change's projects resolve, mapped to their source, and the groups each was offered to.
    /// The review step checks out the offered ones into the reviewers' working folder; verify reads the units a finding names. Null when
    /// <c>PackageSources</c> maps none.
    /// </summary>
    public IReadOnlyList<ResolvedPackageSource>? PackageSources { get; init; }

    /// <summary>GitHub #295: each real group's share of the diff the shared budget cut to hunk headers; null when nothing was shared out.</summary>
    public IReadOnlyList<ReviewPackShard>? Shards { get; init; }

    /// <summary>GitHub #327: the pack budgets this scope got (the repo's, or its size tier's); null without a shared diff.</summary>
    public ReviewPackBudget? Budget { get; init; }

    /// <summary>GitHub #327: what the shared diff's whole sections used of <see cref="Budget"/>, in estimated tokens.</summary>
    public int? DiffTokens { get; init; }

    /// <summary>GitHub #327: the added files the shared diff shows as outlines; null when none.</summary>
    public IReadOnlyList<string>? Outlined { get; init; }

    /// <summary>GitHub #327: per real group, the files left out of the shared diff that its checks point at (its pack names them).</summary>
    public IReadOnlyList<ReviewPackGroupFiles>? GroupFiles { get; init; }
}

/// <summary>GitHub #327: the files left out of the shared diff that one reviewer group's checks point at, most relevant first.</summary>
public sealed record ReviewPackGroupFiles(string GroupKey, IReadOnlyList<string> Relevant);

/// <summary>Check selection, grouping and context packs (design 4.4 to 4.6).</summary>
public static class ReviewSelectionSteps
{
    /// <summary>The LiteLLM route's question limit (design 7.3): candidates are split across calls.</summary>
    public const int MaxQuestionsPerCall = 128;

    private static readonly Dictionary<string, string> Languages = new(StringComparer.OrdinalIgnoreCase)
    {
        [".cs"] = "csharp", [".ts"] = "typescript", [".tsx"] = "typescript", [".js"] = "javascript", [".jsx"] = "javascript",
        [".py"] = "python", [".go"] = "go", [".java"] = "java", [".kt"] = "kotlin", [".rs"] = "rust", [".rb"] = "ruby",
        [".c"] = "c", [".h"] = "cpp", [".cpp"] = "cpp", [".cc"] = "cpp", [".cxx"] = "cpp",
        [".hpp"] = "cpp", [".hh"] = "cpp", [".hxx"] = "cpp", [".ipp"] = "cpp", [".pyi"] = "python",
        [".sql"] = "sql", [".ps1"] = "powershell", [".sh"] = "shell", [".yaml"] = "yaml", [".yml"] = "yaml", [".md"] = "markdown",
    };

    /// <summary>The selection language for a path, or null when its extension is outside the selection map.</summary>
    internal static string? LanguageOf(string path) => Languages.GetValueOrDefault(Path.GetExtension(path));

    /// <summary>
    /// Select (design 4.4): a code prefilter by triggers, the round's bar dropping checks whose
    /// severity cannot clear it (bypass checks stay), then one <c>applies</c> question per candidate.
    /// A candidate refused by every chain entry is included and says so: more review, not less.
    /// </summary>
    public static async Task<NodeResult> SelectChecksAsync(ReviewWalk walk, WorkflowNode node, ReviewNodeExecution execution, CancellationToken ct)
    {
        var set = await walk.ChecksAsync(ct);
        // GitHub #365: a simple-change lane names its checks: no trigger, no applies question.
        if (walk.LatestOf("SimpleChange") is { Outcome: ReviewIntakeSteps.LaneOutcome } simple
            && ReviewWalk.Output<SimpleChangeOutput>(simple) is { Lane: { Count: > 0 } lane } laneOutput)
            return await LaneSelectionAsync(walk, set, lane, laneOutput.RuleIds, ct);
        var scope = await walk.ScopeAsync(ct);
        var diff = await walk.DiffAsync(scope, ct) ?? "";
        var selectionFiles = FilesForSelection(scope.Files, await walk.TemplateBumpRangesAsync(ct));
        var policy = walk.Policy;
        var bar = ReviewRoundsPolicy.BarFor(policy, walk.Run.Round);
        var minimum = ReviewRoundsPolicy.MinSeverity(bar);
        var tags = walk.Run.Categories.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var languages = selectionFiles.Select(f => Languages.GetValueOrDefault(Path.GetExtension(f.Path))).OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var records = new List<CheckSelection>();
        var candidates = new List<ReviewCheck>();
        // GitHub #210: shadow checks (on by default, Review:Policy:ShadowChecks) are candidates of their own: the same bar and
        // triggers, asked in a separate applies call, so the real review's selection request and its answers are unchanged.
        var shadowOn = policy.ForRepo(walk.Run.Subject.Repo).Policy.ShadowChecks;
        var shadowCandidates = new List<ReviewCheck>();
        foreach (var check in set.Checks.Where(c => c.IsActive || (shadowOn && c.IsShadow)))
        {
            // CARD-2280: kind regex is matched by regex-checks. Active and shadow alike, before the round bar and the applies question.
            if (EvaluatedInCode(check))
            {
                records.Add(Record(check, null, false, "kind regex: evaluated in code by regex-checks, no model call"));
                continue;
            }

            var bypass = ReviewRoundsPolicy.IsBypass(check.Flags, policy);
            if (!bypass && check.Severity < minimum)
            {
                records.Add(Record(check, null, false, $"severity {check.Severity} cannot clear round {walk.Run.Round}'s bar ({minimum})"));
                continue;
            }

            if (Trigger(check, selectionFiles, languages, tags, diff) is not { } why)
            {
                records.Add(Record(check, null, false, "no trigger matched"));
                continue;
            }

            (check.IsShadow ? shadowCandidates : candidates).Add(check);
            records.Add(Record(check, null, false, why));
        }

        NodeUsage? usage = null;
        var templateUsages = new List<NodeUsage>();
        string? degraded = null;
        DiffWindow? window = null;
        if (candidates.Count + shadowCandidates.Count > 0)
        {
            try
            {
            var chain = walk.ChainName(node);
            var state = await ReviewStateTemplate.BuildAsync(walk, "select", scope, async token =>
            {
                window = ReviewDiffWindow.Build(diff, policy.DiffWindowChars, walk.Services.GetService<ReviewFileClassifier>());
                return ReviewCategorisation.BuildState(walk.Run.Subject.Title, await walk.PullRequestDescriptionAsync(token),
                    scope.Description, scope.Files, window, null) + $"\nCategories: {string.Join(", ", walk.Run.Categories)}\n";
            }, ct, templateUsages);
            var decisions = walk.Services.GetRequiredService<DecisionChain>();
            async Task DecideAsync(IReadOnlyList<ReviewCheck> asked)
            {
                foreach (var chunk in asked.Chunk(MaxQuestionsPerCall))
                {
                    var questions = chunk.Select(c => DecisionQuestion.Noul(AppliesName(c.Id), c.Selector)).ToList();
                    var decided = await decisions.DecideAsync(chain, new DecisionRequest(state, questions), ct);
                    usage = NodeUsage.Add(usage, NodeUsage.From(decided));
                    foreach (var check in chunk)
                    {
                        var index = records.FindIndex(r => r.Id == check.Id);
                        var trigger = records[index].Reason;
                        if (!decided.Answers.TryGetValue(AppliesName(check.Id), out var answer) || answer.Refused)
                        {
                            records[index] = Record(check, null, true, $"{trigger}; refused by every entry, included");
                            continue;
                        }

                        var p = ReviewIntakeSteps.YesProbability(answer);
                        var selected = p >= policy.SelectThreshold;
                        records[index] = Record(check, p, selected, $"{trigger}; applies p={p:0.00}");
                    }
                }
            }

            await DecideAsync(candidates);
            // GitHub #210: a shadow selection that fails leaves the shadow checks out; it never fails or degrades the real selection.
            try
            {
                await DecideAsync(shadowCandidates);
            }
            catch (DecisionChainException ex)
            {
                foreach (var check in shadowCandidates)
                {
                    var index = records.FindIndex(r => r.Id == check.Id);
                    if (records[index].Probability is null)
                        records[index] = Record(check, null, false, $"{records[index].Reason}; shadow selection unavailable ({ex.Message}), not reviewed");
                }
            }
            }
            catch (DecisionChainException ex) when (walk.ContinuesOnFailure(node))
            {
                // Selection is a filter: without a decision model every check whose trigger matched is reviewed.
                degraded = $"no decision model answered ({ex.Message}); every triggered candidate is included";
                foreach (var check in candidates.Concat(shadowCandidates))
                {
                    var index = records.FindIndex(r => r.Id == check.Id);
                    if (records[index].Probability is null)
                        records[index] = Record(check, null, true, $"{records[index].Reason}; selection unavailable, included");
                }
            }
        }

        var fallback = CoverageFallback(walk, scope, set, records);
        var output = new SelectOutput(set.Sources, set.Problems, records);
        var picked = output.Selected;
        var shadowPicked = output.ShadowSelected;
        await walk.SetStatusAsync(ReviewWalk.ReviewStatusContext, CodeHostStatusState.Pending, $"{picked.Count} checks selected", ct);
        var summary = $"{set.Checks.Count} checks ({set.Sources}): {candidates.Count} candidates, {picked.Count} selected"
            + (picked.Count > 0 ? $": {string.Join(", ", records.Where(r => r.Selected).Select(r => r.Layer is null ? r.Id
                : r.DerivedFrom is null ? $"{r.Id} ({r.Layer})" : $"{r.Id} ({r.Layer}, from {r.DerivedFrom})"))}" : "")
            // GitHub #210: the shadow checks, apart from the real selection (reviewed, never posted or counted).
            + (shadowCandidates.Count > 0 ? $"\nShadow: {shadowCandidates.Count} candidates, {shadowPicked.Count} selected"
                + (shadowPicked.Count > 0 ? $": {string.Join(", ", shadowPicked)} (reviewed in shadow, never posted)" : "") : "")
            + (set.Problems.Count > 0 ? $"\n{set.Problems.Count} check files skipped: {string.Join("; ", set.Problems.Take(5))}" : "")
            // GitHub #179: each change to a check a guard refused (the run keeps the check as the layers above set it).
            + (set.Guards.Count > 0 ? $"\nGuards: {string.Join(" | ", set.Guards.Select(g => g.Describe()))}" : "")
            + (window is { Complete: false } ? $"\nSaw {window.DescribeByClass()}" : "")
            + (fallback is null ? "" : $"\n{fallback}");
        foreach (var extra in templateUsages)
            usage = NodeUsage.Add(usage, extra);
        var result = NodeResult.Ok(null, summary, output, usage);
        return degraded is null ? result : result.AsDegraded(degraded);
    }

    /// <summary>
    /// GitHub #389: an incremental round (or moved-base interdiff) whose own change still needs a review (it has files and, with
    /// <c>CarryOver</c>, does more than remove lines) and for which select picked no check selects the coverage fallback check with no
    /// question, so a cheap reviewer covers the round instead of a person (the #291 guard). Grouping runs it on the fallback tier.
    /// Returns the line the summary adds, or null when the fallback does not apply.
    /// </summary>
    internal static string? CoverageFallback(ReviewWalk walk, DeltaScope scope, ReviewCheckSet set, List<CheckSelection> records)
    {
        if (records.Any(r => r.Selected) || scope.Files.Count == 0 || !scope.IsRelative || !ReviewCoverage.Applies(walk))
            return null;
        var coverage = walk.Policy.ForRepo(walk.Run.Subject.Repo).Policy.Coverage;
        if ((coverage.CarryOver && ReviewCoverage.RemovesOnly(scope.Files)) || coverage.FallbackCheckId() is not { } id)
            return null;
        var check = set.Checks.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));
        var index = check is null ? -1 : records.FindIndex(r => string.Equals(r.Id, check.Id, StringComparison.OrdinalIgnoreCase));
        if (check is not { IsActive: true } || EvaluatedInCode(check) || index < 0)
            return $"Coverage fallback {id} is not an active model check of this run, so no reviewer covers this round "
                + "(Review:Policy:Coverage:FallbackCheck)";
        records[index] = records[index] with
        {
            Selected = true, Fallback = true,
            Reason = $"{records[index].Reason}; coverage fallback: no check was selected for this incremental round "
                + $"(Review:Policy:Coverage:FallbackCheck), reviewed on the {coverage.FallbackTier} tier",
        };
        return $"Coverage fallback: no check was selected for this incremental round, so {check.Id} reviews it on the "
            + $"{coverage.FallbackTier} tier (Review:Policy:Coverage, GitHub #389)";
    }

    /// <summary>
    /// GitHub #389: the coverage fallback check select picked runs on <c>Review:Policy:Coverage:FallbackTier</c>, whatever its own route.
    /// </summary>
    internal static IReadOnlyDictionary<string, ReviewModelRoute> WithCoverageFallback(ReviewWalk walk,
        IReadOnlyDictionary<string, ReviewModelRoute> routes, Layers.ReviewBundleModelResolution models)
    {
        var ids = ReviewWalk.Output<SelectOutput>(walk.LatestOf(ReviewWorkflowSteps.SelectChecks))?.Candidates
            .Where(c => c.Selected && c.Fallback).Select(c => c.Id).ToList() ?? [];
        if (ids.Count == 0)
            return routes;
        var tier = walk.Policy.ForRepo(walk.Run.Subject.Repo).Policy.Coverage.FallbackTier?.Trim();
        tier = (models.CanonicalTier(string.IsNullOrEmpty(tier) ? "cheap" : tier) ?? "cheap").Trim().ToLowerInvariant();
        var copy = new Dictionary<string, ReviewModelRoute>(routes, StringComparer.OrdinalIgnoreCase);
        foreach (var id in ids)
            copy[id] = new ReviewModelRoute(ReviewModelChoice.TierKind, tier, ReviewModelRoute.CoverageSource);
        return copy;
    }

    /// <summary>
    /// GitHub #365: the selection of a simple-change lane: each active check the lane names is selected with no question, unless its
    /// severity cannot clear the round's bar (bypass checks stay); a kind regex check was matched by regex-checks already; every other
    /// check, shadow ones included, is left out.
    /// </summary>
    private static async Task<NodeResult> LaneSelectionAsync(ReviewWalk walk, ReviewCheckSet set, IReadOnlyList<string> lane,
        IReadOnlyList<string> rules, CancellationToken ct)
    {
        var policy = walk.Policy;
        var minimum = ReviewRoundsPolicy.MinSeverity(ReviewRoundsPolicy.BarFor(policy, walk.Run.Round));
        var by = $"simple-change lane ({string.Join(", ", rules)})";
        var records = new List<CheckSelection>();
        foreach (var check in set.Checks.Where(c => c.IsActive || c.IsShadow))
        {
            if (!lane.Contains(check.Id, StringComparer.OrdinalIgnoreCase))
                records.Add(Record(check, null, false, $"not in the {by}"));
            else if (EvaluatedInCode(check))
                records.Add(Record(check, null, false, "kind regex: evaluated in code by regex-checks, no model call"));
            else if (!check.IsActive)
                records.Add(Record(check, null, false, $"in the {by}, but status {check.Status}"));
            else if (!ReviewRoundsPolicy.IsBypass(check.Flags, policy) && check.Severity < minimum)
                records.Add(Record(check, null, false, $"in the {by}, but severity {check.Severity} cannot clear round {walk.Run.Round}'s bar ({minimum})"));
            else
                records.Add(Record(check, null, true, $"in the {by}: selected with no question"));
        }

        var output = new SelectOutput(set.Sources, set.Problems, records);
        var picked = output.Selected;
        await walk.SetStatusAsync(ReviewWalk.ReviewStatusContext, CodeHostStatusState.Pending, $"{picked.Count} checks selected", ct);
        var summary = $"{set.Checks.Count} checks ({set.Sources}): the {by} selected {picked.Count} with no question"
            + (picked.Count > 0 ? $": {string.Join(", ", picked)}" : "")
            + (set.Problems.Count > 0 ? $"\n{set.Problems.Count} check files skipped: {string.Join("; ", set.Problems.Take(5))}" : "")
            + (set.Guards.Count > 0 ? $"\nGuards: {string.Join(" | ", set.Guards.Select(g => g.Describe()))}" : "");
        return NodeResult.Ok(null, summary, output);
    }

    /// <summary>Grouping (design 4.5) of the checks select picked in this iteration.</summary>
    public static async Task<NodeResult> GroupChecksAsync(ReviewWalk walk, WorkflowNode node, ReviewNodeExecution execution, CancellationToken ct)
    {
        var selected = await SelectedChecksAsync(walk, ct);
        // GitHub #143: each check's model from its front matter, folder or category; the rest follow the severity rule.
        // GitHub #165: a run's own reviewer routes (an eval variant's) lie over Review:Reviewers.
        // GitHub #174: the layer bundles' models.yaml lie over the instance's routes, under the run's own.
        var models = await walk.ReviewModelsAsync(ct);
        walk.Warnings.AddRange(models.Problems);
        // GitHub #389: the coverage fallback check runs on the policy's fallback tier.
        var routes = WithCoverageFallback(walk, ReviewModelRouting.ResolveAll(selected, models), models);
        var agents = walk.Services.GetService<IOptions<ReviewAgentSettings>>()?.Value ?? new ReviewAgentSettings();
        // GitHub #179: a check routed below the minimum tier a guard sets for its category, id or folder runs on that tier; the run
        // records the guard, the layer that set it and the layer whose route it raised.
        var guardDecisions = new List<Layers.ReviewGuardDecision>();
        var guards = await walk.GuardsAsync(ct);
        if (guards.Any(Layers.ReviewGuardKinds.Models))
        {
            routes = Layers.ReviewGuardEnforcement.ApplyMinTiers(selected, routes, guards, agents.EffectiveTiers, guardDecisions,
                (check, route) => ReviewEffectiveConfig.RouteLayer(check, route, models.Settings, models.Origins), models);
            walk.RecordGuards(guardDecisions);
        }
        if (routes.Count > 0)
        {
            var chains = walk.Services.GetService<CompletionChain>();
            var problems = ReviewModelRouting.Problems(routes, selected, agents, chains is null ? null : new Func<string, bool>(chains.IsConfigured));
            if (problems.Count > 0)
                return NodeResult.Fail("Reviewer model configuration error: " + string.Join("; ", problems));
        }

        var packSettings = walk.Services.GetService<IOptions<ReviewContextSelectionSettings>>()?.Value.Packs ?? new();
        var (real, routedGrouping) = Grouped(walk, selected, routes, agents, packSettings.Mode);
        // GitHub #210: the shadow checks select picked, grouped by the same rules among themselves (never mixed into a real group, so
        // the real review's packs and answers are unchanged), each group keyed shadow-<key>.
        var shadow = ShadowGroups(walk, await ShadowSelectedChecksAsync(walk, ct), models, agents, packSettings.Mode, out var shadowNote);
        if (shadowNote is not null)
            walk.Warnings.Add(shadowNote);
        // GitHub #390: each group's checks' prompt hashes, which the model-call cache keys its reviewer on (not the whole checks layer).
        var catalogue = (await walk.ChecksAsync(ct)).Checks.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        var groups = ReviewGrouping.ExpandReviewerCounts(shadow.Count == 0 ? real : [.. real, .. shadow], models.ReviewerCounts)
            .Select(g => g with { CheckHashes = Cache.ReviewModelCacheKey.CheckHashes(g.CheckIds, catalogue) }).ToList();
        var shadowCount = groups.Count(group => group.Shadow);
        var summary = groups.Count == 0
            ? "No checks selected: no reviewer groups"
            : $"{groups.Count} groups: " + string.Join(", ", groups.Select(g => $"{g.Key} ({g.CheckIds.Count}{(g.Bypass ? ", bypass" : "")}"
                + (g.Route is { IsSeverity: false } route ? $", {route.Describe()}" : "")
                + (g.RoutedFrom is { Count: > 0 } moved ? $", routed from {string.Join('+', moved)}" : "") + ")"))
            + (routes.Count > 0 && routedGrouping != ReviewRoutedGrouping.Split ? $"; routed grouping {routedGrouping}" : "")
            + (guardDecisions.Count > 0 ? $"\nGuards: {string.Join(" | ", guardDecisions.Select(d => d.Describe()))}" : "")
            + (shadowCount > 0 ? $"\nShadow: {shadowCount} groups of shadow checks, reviewed apart and never posted" : "")
            + (shadowNote is null ? "" : $"\n{shadowNote}");
        return NodeResult.Ok(null, summary, new GroupOutput(groups)
        {
            PackMode = packSettings.Mode,
            PackBudgetTokens = packSettings.Mode == ReviewPackContextMode.UnitsPerCheck ? packSettings.BudgetTokens : null,
        });
    }

    /// <summary>
    /// GitHub #210: the shadow checks' own groups: the same grouping rules (routes, bypass categories, token budget, routed grouping,
    /// per-check packs) applied to the shadow checks alone, each key prefixed <see cref="ReviewGroup.ShadowPrefix"/>. A route the
    /// instance cannot serve leaves the shadow checks out with a note (<paramref name="note"/>); it never fails the real review.
    /// Guards' minimum tiers are not applied: nothing a shadow check finds is posted or counted.
    /// </summary>
    private static IReadOnlyList<ReviewGroup> ShadowGroups(ReviewWalk walk, IReadOnlyList<ReviewCheck> shadow, Layers.ReviewBundleModelResolution models,
        ReviewAgentSettings agents, ReviewPackContextMode mode, out string? note)
    {
        note = null;
        if (shadow.Count == 0)
            return [];
        var routes = ReviewModelRouting.ResolveAll(shadow, models);
        if (routes.Count > 0)
        {
            var chains = walk.Services.GetService<CompletionChain>();
            var problems = ReviewModelRouting.Problems(routes, shadow, agents, chains is null ? null : new Func<string, bool>(chains.IsConfigured));
            if (problems.Count > 0)
            {
                note = "Shadow checks not reviewed: reviewer model configuration error: " + string.Join("; ", problems);
                return [];
            }
        }

        var (groups, _) = Grouped(walk, shadow, routes, agents, mode);
        return groups.Select(g => g with { Key = ReviewGroup.ShadowPrefix + g.Key, Shadow = true }).ToList();
    }

    /// <summary>GitHub #210: the shadow checks select picked for a shadow review in this iteration, from the catalogue.</summary>
    public static async Task<IReadOnlyList<ReviewCheck>> ShadowSelectedChecksAsync(ReviewWalk walk, CancellationToken ct)
    {
        var ids = ReviewWalk.Output<SelectOutput>(walk.LatestOf(ReviewWorkflowSteps.SelectChecks))?.ShadowSelected ?? [];
        if (ids.Count == 0)
            return [];
        var checks = (await walk.ChecksAsync(ct)).Checks.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        return ids.Select(id => checks.GetValueOrDefault(id)).OfType<ReviewCheck>().ToList();
    }

    /// <summary>The groups of <paramref name="selected"/> under <paramref name="routes"/>, and the repo's routed grouping.</summary>
    private static (IReadOnlyList<ReviewGroup> Groups, string RoutedGrouping) Grouped(ReviewWalk walk, IReadOnlyList<ReviewCheck> selected,
        IReadOnlyDictionary<string, ReviewModelRoute> routes, ReviewAgentSettings agents, ReviewPackContextMode mode)
    {
        // GitHub #153: how routed checks are grouped (split, the default; absorb; merge) is a per-repo policy option.
        var routedGrouping = ReviewRoutedGrouping.Parse(walk.Policy.ForRepo(walk.Run.Subject.Repo).Policy.RoutedGrouping) ?? ReviewRoutedGrouping.Split;
        var groups = ReviewGrouping.Group(selected, walk.Policy.EffectiveBypassCategories, walk.Policy.GroupTokenBudget, walk.Policy.OwnGroupChecks,
            routes, routedGrouping, agents.EffectiveTiers);
        if (mode == ReviewPackContextMode.UnitsPerCheck)
            groups = ReviewGrouping.PerCheck(groups, selected, routes);
        return (groups, routedGrouping);
    }

    /// <summary>
    /// GitHub #172 follow-up: the number of reviewer passes for the earlier context plan's run budget, including shadow passes.
    /// A minimum-tier guard can change this forecast by moving a check between groups or tiers with different reviewer counts.
    /// The grouping step records guard decisions and route warnings, and the packs step reports the actual passes.
    /// </summary>
    /// <summary>GitHub #275: the real reviewer groups the group node is expected to form from the selected checks (no shadow groups or replicas).</summary>
    internal static async Task<IReadOnlyList<ReviewGroup>> ExpectedGroupsAsync(ReviewWalk walk, IReadOnlyList<ReviewCheck> selected, CancellationToken ct)
    {
        var models = await walk.ReviewModelsAsync(ct);
        var routes = ReviewModelRouting.ResolveAll(selected, models);
        var agents = walk.Services.GetService<IOptions<ReviewAgentSettings>>()?.Value ?? new ReviewAgentSettings();
        var mode = walk.Services.GetService<IOptions<ReviewContextSelectionSettings>>()?.Value.Packs.Mode ?? ReviewPackContextMode.Diff;
        return Grouped(walk, selected, routes, agents, mode).Groups;
    }

    internal static async Task<int> ExpectedGroupCountAsync(ReviewWalk walk, IReadOnlyList<ReviewCheck> selected, CancellationToken ct)
    {
        var models = await walk.ReviewModelsAsync(ct);
        var routes = ReviewModelRouting.ResolveAll(selected, models);
        var agents = walk.Services.GetService<IOptions<ReviewAgentSettings>>()?.Value ?? new ReviewAgentSettings();
        var mode = walk.Services.GetService<IOptions<ReviewContextSelectionSettings>>()?.Value.Packs.Mode ?? ReviewPackContextMode.Diff;
        var (real, _) = Grouped(walk, selected, routes, agents, mode);
        var shadow = ShadowGroups(walk, await ShadowSelectedChecksAsync(walk, ct), models, agents, mode, out _);
        return ReviewGrouping.ExpandReviewerCounts(shadow.Count == 0 ? real : [.. real, .. shadow], models.ReviewerCounts).Count;
    }

    /// <summary>
    /// Stores each reviewer pack with its hash. Default groups share a diff prefix and its file ledger.
    /// Experimental groups share the run metadata and receive their own ranked evidence.
    /// </summary>
    public static async Task<NodeResult> BuildPacksAsync(ReviewWalk walk, WorkflowNode node, ReviewNodeExecution execution, CancellationToken ct)
    {
        var grouping = ReviewWalk.Output<GroupOutput>(walk.LatestOf(ReviewWorkflowSteps.GroupChecks));
        var groups = grouping?.Groups ?? [];
        var mode = grouping?.PackMode ?? ReviewPackContextMode.Diff;
        var perCheck = mode == ReviewPackContextMode.UnitsPerCheck;
        var checks = (await walk.ChecksAsync(ct)).Checks.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        var templateUsages = new List<NodeUsage>();
        var prefix = perCheck ? null : await ReviewStateTemplate.TryBuildAsync(walk, "packs", ct, usages: templateUsages);
        DeltaScope? scope = null;
        List<ReviewPackLedgerEntry> ledger = [];
        List<ReviewPromptSpan> spans = [];
        ReviewPackDiff? packDiff = null;
        ReviewPackBudget? packBudget = null;
        if (prefix is null)
        {
            scope = await walk.ScopeAsync(ct);
            var diff = perCheck ? null : await walk.DiffAsync(scope, ct);
            // GitHub #327: the pack budgets for this change's size (the repo's, then the size tier it falls in).
            packBudget = PackBudget(walk, scope, diff);
            var open = await ReviewIntakeSteps.OpenFindingsAsync(walk, ct);
            // GitHub #268: what the author deferred, so a later round does not raise it again as new.
            var deferred = await walk.Store.TrackedOpenFindingsAsync(walk.Key, [ReviewFindingStatus.Deferred], ct);
            // GitHub #71: the description and optional whole files help reviewers without a checkout.
            var description = await walk.PullRequestDescriptionAsync(ct);
            IReadOnlyList<(string Path, string Text)> wholeFiles = perCheck ? [] : await WholeFilesAsync(walk, scope, packBudget, ct);
            // GitHub #161: the shared prefix ranks by relevance to every group's checks, so it stays byte-identical across groups.
            // GitHub #210: shadow groups do not count, so a shadow check never changes the real review's prefix.
            var selected = groups.Where(g => !g.Shadow).SelectMany(g => g.CheckIds).Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(id => checks.GetValueOrDefault(id)).OfType<ReviewCheck>().ToList();
            // GitHub #237: the plan approved at the architecture stage, so reviewers check the code still matches it.
            var approvedPlan = walk.Run.Subject.PrNumber is int number && walk.Services.GetService<IFlowStore>() is { } flows
                ? await flows.ApprovedPlanAsync(walk.Run.Subject.Repo, number, ct)
                : null;
            (prefix, ledger, packDiff) = Prefix(walk, scope, diff, open, description, wholeFiles, spans, includeDiff: !perCheck, selected, approvedPlan,
                deferred, packBudget);
        }
        else
        {
            prefix = prefix.TrimEnd() + "\n\n";
            spans.Add(new("template-context", 0, prefix.Length));
        }
        // GitHub #172: the context plan's shared section (full files and snippets in class-then-path order, then the summaries) is
        // part of the shared prefix, so it is the same bytes for every group; files only one group's checks declared go in its tail.
        ReviewContextPlanPack? planPack = null;
        if (!perCheck && ReviewContextPlanSteps.PlanOf(walk) is { } plan)
        {
            // GitHub #210: the shared section is planned over the real groups only; a shadow group gets no tail of its own.
            planPack = await ReviewContextPlanPack.BuildAsync(walk, plan, groups.Where(g => !g.Shadow && g.OriginalGroupKey is null).ToList(), ct);
            spans.Add(new("context-plan", prefix.Length, planPack.Shared.Length));
            prefix += planPack.Shared;
            ledger.AddRange(PlanLedger(walk, plan, planPack));
        }
        // GitHub #95: a version bump is reviewed as the source range it ships.
        var shipped = await ShippedRangesAsync(walk, ct);
        var shippedSection = ReviewShippedChanges.Section(shipped, walk.Policy.DiffWindowChars);
        spans.Add(new("shipped-diff", prefix.Length, shippedSection.Length));
        prefix += shippedSection;
        // GitHub #222: resolved versions, shared ranges and diamond splits. Empty unless a dependency manifest changed, so other
        // packs stay byte-identical. A failure here is a warning: the review still runs on the diff.
        var dependency = groups.Count == 0 ? DependencyGraphReport.Empty : await DependencySectionAsync(walk, ct);
        if (dependency.Section.Length > 0)
        {
            spans.Add(new("dependency-graph", prefix.Length, dependency.Section.Length));
            prefix += dependency.Section;
        }
        // GitHub #232: first-party packages the change's projects resolve, mapped to their source. Each goes to the groups whose checks
        // name it or whose pack references it (all groups when the change bumps it), after the shared prefix, so other packs and the
        // prefix stay byte-identical.
        IReadOnlyList<ResolvedPackageSource> packageSources = groups.Count == 0 ? [] : await PackageSourcesAsync(walk, ct);
        // GitHub #80: what the analyzers already reported, so reviewers do not repeat it.
        var sarif = ReviewSarif.PackSection(ReviewWalk.Output<ReviewerOutput>(walk.LatestOf(ReviewSarif.Step))?.Findings ?? []);
        spans.Add(new("analyzer-output", prefix.Length, sarif.Length));
        prefix += sarif;
        var prefixHash = Sha(prefix);
        // GitHub #72: the instance and repo reviewer instructions close every pack.
        var reviewSettings = walk.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        var sourceProblems = new List<string>();
        var sourceLayers = reviewSettings.Sources is { Count: > 0 } configuredSources
            ? await Checks.ReviewSources.LoadInstructionsAsync(walk.Services.GetRequiredService<CodeHostRouter>(), configuredSources, sourceProblems, ct,
                await ReviewSourcePins.EffectiveAsync(walk.Store.SourcePins, configuredSources, ct))
            : [];
        // GitHub #119: the instance's per-repo instructions sit between the instance-wide file and the repo's own.
        // GitHub #154: the repo's configured trust context (none by default) is a layer too, not part of the brief.
        // GitHub #174: each org, team and facet bundle's prompts/reviewer.md follows the instance's layers, in layer order.
        // GitHub #176: the bundles' anchored patches (prompts/*.patch.md) change named sections of the instructions and the brief.
        var bundles = await walk.BundlesAsync(ct);
        var patchSet = bundles.Count == 0 ? null : Layers.ReviewPromptPatchSet.From(bundles, reviewSettings.Layers);
        var bundlePrompts = bundles
            .Where(b => Layers.ReviewLayerKinds.AboveRepo(b.Kind) && (patchSet is { IsEmpty: false } || b.File(Layers.ReviewBundleLayout.ReviewerPrompt) is not null))
            .Select(b => (ReviewReviewerInstructions.BundlePrefix + b.Label, b.File(Layers.ReviewBundleLayout.ReviewerPrompt) ?? "")).ToList();
        var pathPrompts = bundles
            .Where(b => b.Kind == Layers.ReviewLayerKinds.Path && (patchSet is { IsEmpty: false } || b.File(Layers.ReviewBundleLayout.ReviewerPrompt) is not null))
            .Select(b => (ReviewReviewerInstructions.BundlePrefix + b.Label, b.File(Layers.ReviewBundleLayout.ReviewerPrompt) ?? "")).ToList();
        var instructions = await ReviewReviewerInstructions.LoadAsync(
            reviewSettings.ReviewerInstructionsPath, walk.Host, walk.Binding.Target,
            walk.Iteration.BaseSha ?? walk.Run.Subject.BaseSha, ct, sourceLayers, reviewSettings.RepoReviewerInstructions,
            reviewSettings.TrustContextFor(walk.Binding.Target.Repo), bundlePrompts, patchSet,
            bundles.FirstOrDefault(b => b.Kind == Layers.ReviewLayerKinds.Repo)?.Label, pathPrompts);
        var (briefPatches, promptConflicts) = RecordPromptPatches(walk, patchSet, instructions);

        // GitHub #295: the files the shared budget cut to hunk headers are shared out among the real groups (a replica gets its original's
        // share), so each changed production file is whole in some group's pack.
        var shards = packDiff is null || perCheck ? new Dictionary<string, ReviewPackShard>()
            : ReviewPackShards.Assign(packDiff, groups.Where(g => !g.Shadow && g.OriginalGroupKey is null)
                    .Select(g => (g.Key, Relevance(g.CheckIds.Select(id => checks.GetValueOrDefault(id)).OfType<ReviewCheck>().ToList()))).ToList(),
                (int)Math.Min((long)Math.Max(0, packBudget?.ShardTokens ?? walk.Policy.ForRepo(walk.Run.Subject.Repo).Policy.PackShardTokenBudget) * 4,
                    int.MaxValue));
        ledger.AddRange(ShardLedger(walk, shards.Values, packDiff));

        var store = walk.Store;
        var iteration = walk.Iteration.Iteration;
        await store.DeletePackLedgerAsync(walk.Key, iteration, ct);
        foreach (var row in ledger)
        {
            store.AddPackLedgerEntry(row);
        }
        var existing = await store.TrackedContextPacksAsync(walk.Key, iteration, ct);

        if (packageSources.Count > 0)
        {
            packageSources = ReviewPackageSources.Offer(packageSources, groups.Select(g => (g.Key, prefix + Suffix(g, checks, packDiff, planPack, shards),
                (IReadOnlyList<ReviewCheck>)g.CheckIds.Select(id => checks.GetValueOrDefault(id)).OfType<ReviewCheck>().ToList())).ToList());
        }

        // GitHub #268: on a later push, groups that run a review-config check also see the review configuration against the base.
        bool RunsConfigCheck(ReviewGroup group) =>
            group.CheckIds.Any(id => checks.GetValueOrDefault(id) is { } check && ReviewConfigBaseline.IsReviewConfig(check));
        var configChecks = groups.Where(RunsConfigCheck).SelectMany(g => g.CheckIds).Select(id => checks.GetValueOrDefault(id))
            .OfType<ReviewCheck>().Where(ReviewConfigBaseline.IsReviewConfig).DistinctBy(c => c.Id, StringComparer.OrdinalIgnoreCase).ToList();
        var (configBaseline, configPaths) = scope is null ? ("", []) : await ReviewConfigBaseline.BuildAsync(walk, scope, configChecks, ct);

        var refs = new List<PackRef>();
        foreach (var group in groups)
        {
            var (content, reference) = await ComposePackAsync(walk, group, checks, prefix, spans, instructions.Section,
                perCheck ? scope : null, grouping?.PackBudgetTokens ?? 4_000, ct, packDiff, planPack, instructions.SectionSpans,
                ReviewPackageSources.Section(packageSources, group.Key), RunsConfigCheck(group) ? configBaseline : null, shards);
            var pack = existing.FirstOrDefault(p => p.GroupKey == group.Key);
            if (pack is null)
            {
                pack = new ReviewContextPack { Id = Guid.NewGuid(), RunId = walk.Run.Id, Iteration = iteration, GroupKey = group.Key };
                store.AddContextPack(pack);
            }

            pack.Content = content;
            pack.Hash = reference.Hash;
            pack.PrefixHash = prefixHash;
            pack.TokenEstimate = reference.Tokens;
            pack.CreatedAt = walk.Now();
            refs.Add(reference);
        }

        foreach (var stale in existing.Where(p => groups.All(g => g.Key != p.GroupKey)))
            store.RemoveContextPack(stale);

        var included = ledger.Count(l => l.Included);
        execution.InputsHash = prefixHash;
        var summary = refs.Count == 0
            ? "No reviewer groups: no packs"
            : $"{refs.Count} packs, prefix {prefixHash[..12]} ({prefix.Length / 4} tokens); ledger {included} included, {ledger.Count - included} left out";
        // GitHub #161: which file classes the shared diff holds, for example "3 of 3 production files, 0 of 218 snapshot/fixture files (summarised)".
        if (packDiff is { Classes.Count: > 0 })
            summary += $"\nDiff: {packDiff.DescribeByClass()}";
        // GitHub #331: summarised classes sent whole (InPack whole) are often most of the prefix; say how much.
        if (packDiff is { SummarisedWholeChars: > 0 } && prefix.Length > 0)
            summary += $"\nSummarised classes sent whole: about {packDiff.SummarisedWholeChars / 4} tokens of the {prefix.Length / 4}-token prefix "
                + $"({Math.Min(100, packDiff.SummarisedWholeChars * 100 / prefix.Length)}%)";
        if (refs.Count > 0 && ReviewPackShards.Describe(shards.Values, packDiff) is { } shardLine)
            summary += $"\nDiff shards: {shardLine}";
        // GitHub #295: where the diff came from when the pull request diff was refused (compare, the git mirror, or none).
        if (refs.Count > 0 && scope is not null && ReviewDiffSources.Note(walk.DiffSourceOf(scope.Range)) is { } diffSource)
            summary += $"\nDiff source: {diffSource}";
        // GitHub #296: a refused diff, or one with no text for some changed files, warns on the run (and the coverage says it on the PR).
        if (scope is not null && packDiff is not null
            && ReviewDiffSources.Warning(walk.DiffSourceOf(scope.Range), ReviewDiffSources.WithoutText(scope.Files, packDiff.Sections), scope.Files.Count) is
                { } diffWarning && !walk.Warnings.Contains(diffWarning))
            walk.Warnings.Add(diffWarning);
        // GitHub #172: what the context plan added to the shared prefix. GitHub #172 follow-up: and what it adds per run, since each
        // group whose first request misses the shared prefix in the prompt cache writes it again.
        if (planPack is { Plan.PrefetchOnly: false } held)
            summary += $"\nContext plan: {held.Plan.Count(ReviewContextPlanDecision.Full)} full, {held.Plan.Count(ReviewContextPlanDecision.Snippet)} snippet, "
                + $"{held.Plan.Count(ReviewContextPlanDecision.Summary)} summary, {held.Plan.Count(ReviewContextPlanDecision.Skip)} skip "
                + $"({planPack.Shared.Length / 4} tokens shared x {refs.Count} {(refs.Count == 1 ? "group" : "groups")} = "
                + $"{(long)planPack.Shared.Length / 4 * refs.Count} extra prompt tokens per run"
                + (held.Plan.Budget is { } sized && sized.Groups != refs.Count ? $"; the plan sized its budget for {sized.Groups} groups" : "") + ")";
        // GitHub #275: what the per-group prefetch added (the group tails, and its shared files once per group).
        if (planPack?.Plan.Prefetch is { } prefetchSummary)
            summary += $"\n{prefetchSummary.Describe()}";
        // GitHub #173 follow-up: whether the packs hold the changed code's callers and consumers (api reviewers run their tool loop if not).
        // GitHub #275: a prefetch-only plan (the shared plan off) says nothing about coverage, as without a plan.
        var coverage = planPack is null || planPack.Plan.PrefetchOnly ? null : ReviewContextPlanCoverage.Of(planPack.Plan, planPack.Held);
        if (coverage is not null)
            summary += $"\nPack coverage: {(coverage.Sufficient ? "sufficient" : "insufficient")}: {coverage.Reason}";
        summary += $"\nPack mode: {mode}";
        summary += ReviewShippedChanges.Notes(shipped);
        summary += dependency.Notes;
        summary += ReviewPackageSources.Notes(packageSources);
        if (configPaths.Count > 0)
            summary += $"\nReview configuration against the base {ReviewIntake.Short(walk.WholeRange.BaseSha)}: {configPaths.Count} "
                + $"{(configPaths.Count == 1 ? "file" : "files")} ({string.Join(", ", configPaths)}) for "
                + string.Join(", ", groups.Where(RunsConfigCheck).Select(g => g.Key));
        if (instructions.Hash is { } instructionsHash)
            summary += $"\nReviewer instructions {instructionsHash[..12]} ({string.Join(" + ", instructions.Layers)})";
        // GitHub #176: what the layers' anchored prompt patches did; a conflict flags the run (its stamp and this summary).
        if (patchSet is { IsEmpty: false } && PatchSummary(walk) is { Length: > 0 } patchLine)
            summary += $"\n{patchLine}";
        // GitHub #177: each override the run keeps at its last merged result or leaves out (the last good result) flags the run, with why.
        if (Layers.ReviewConfigBundleStamp.Read(walk.Run.ConfigBundles) is { Drift: { Count: > 0 } drift } driftStamp)
        {
            summary += $"\n{driftStamp.DriftLine()}";
            walk.Warnings.AddRange(drift.Where(d => !walk.Warnings.Contains(d)).ToList());
        }
        NodeUsage? packUsage = null;
        foreach (var extra in templateUsages)
            packUsage = NodeUsage.Add(packUsage, extra);
        return NodeResult.Ok(null, summary, new PacksOutput(prefixHash, refs, included, ledger.Count - included)
        {
            InstructionsHash = instructions.Hash,
            InstructionLayers = instructions.Layers,
            Mode = mode,
            DiffClasses = packDiff?.Classes ?? [],
            BriefPatches = briefPatches,
            PromptConflicts = promptConflicts,
            ContextPlanTokens = planPack is null ? null : planPack.Shared.Length / 4,
            Coverage = coverage,
            DependencyGraph = dependency.Section.Length == 0 ? null : dependency.Section,
            PackageSources = packageSources.Count == 0 ? null : packageSources,
            Shards = shards.Count == 0 ? null : shards.Values.ToList(),
            Budget = packDiff is null ? null : packBudget,
            DiffTokens = packDiff is null ? null : (int)Math.Min(packDiff.Files.Where(f => f.State == ReviewPackDiffState.Full).Sum(f => (long)f.Chars) / 4, int.MaxValue),
            Outlined = packDiff?.Files.Where(f => f.State == ReviewPackDiffState.Outlined).Select(f => f.Path).Distinct(StringComparer.Ordinal).ToList() is { Count: > 0 } outlined
                ? outlined : null,
            GroupFiles = packDiff is null ? null
                : groups.Where(g => !g.Shadow).Select(g => new ReviewPackGroupFiles(g.Key, LeftOutFor(g, checks, packDiff).Select(f => f.Path).ToList())).ToList(),
        }, packUsage);
    }

    /// <summary>
    /// GitHub #327: the pack budgets for <paramref name="scope"/>: the repo's <c>PackDiffTokenBudget</c>, <c>PackShardTokenBudget</c> and
    /// <c>FullDiffTokens</c>, overridden by the pack tier the scope's diff (estimated tokens) falls in.
    /// </summary>
    internal static ReviewPackBudget PackBudget(ReviewWalk walk, DeltaScope scope, string? diff)
    {
        var paths = scope.Files.Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
        var chars = diff is null ? 0L : ReviewDiffAnchors.Sections(diff).Where(s => paths.Contains(s.Key)).Sum(s => (long)s.Value.Length);
        return walk.Policy.ForRepo(walk.Run.Subject.Repo).Policy.PackBudgetFor(chars / 4);
    }

    /// <summary>
    /// GitHub #176: records the reviewer instructions and the reviewer brief as resolved on the run's stamp (with every patch file
    /// that names no prompt it can patch), and returns the brief patches that apply cleanly (checked against the built-in brief) and
    /// the conflicts. With no patch set nothing is recorded.
    /// </summary>
    private static (IReadOnlyList<ReviewPromptPatch>? Brief, IReadOnlyList<string>? Conflicts) RecordPromptPatches(ReviewWalk walk,
        Layers.ReviewPromptPatchSet? patchSet, ReviewerInstructions instructions)
    {
        if (patchSet is null)
            return (null, null);
        if (instructions.Prompt is { } reviewer)
            walk.RecordPrompt(reviewer);

        var (applied, briefEntry) = AppliedBriefPatches(patchSet);
        if (briefEntry is not null)
            walk.RecordPrompt(briefEntry);

        var unknown = patchSet.For(Layers.ReviewPromptTargets.Unknown).ToList();
        if (unknown.Count > 0)
        {
            var invalid = new Layers.ReviewPromptResolution(Layers.ReviewPromptTargets.Unknown, patchSet);
            foreach (var patch in unknown)
                invalid.Apply(patch);
            walk.RecordPrompt(invalid.Entry());
        }

        var conflicts = Layers.ReviewConfigBundleStamp.Read(walk.Run.ConfigBundles)?.PromptConflicts;
        walk.Warnings.AddRange(conflicts ?? []);
        walk.Warnings.AddRange(patchSet.Problems);
        return (applied is { Count: > 0 } ? applied : null, conflicts);
    }

    /// <summary>
    /// GitHub #176: the layers' patches of the reviewer brief that apply (checked against the built-in brief), each carrying only its
    /// applied operations (GitHub #179: a guard may refuse one), and the brief's resolution for the stamp; (null, null) with none.
    /// GitHub #181: the final prompt preview gives the reviewers the same patches.
    /// </summary>
    internal static (List<ReviewPromptPatch>? Applied, Layers.ReviewPromptStampEntry? Entry) AppliedBriefPatches(Layers.ReviewPromptPatchSet? patchSet)
    {
        if (patchSet is null || !patchSet.For(Layers.ReviewPromptTargets.ReviewerBrief).Any())
            return (null, null);
        var brief = new Layers.ReviewPromptResolution(Layers.ReviewPromptTargets.ReviewerBrief, patchSet);
        brief.Add(Layers.ReviewPromptAnchors.BuiltIn, DelegationReviewAgentRunner.CanonicalBrief());
        var applied = new List<ReviewPromptPatch>();
        foreach (var patch in patchSet.For(Layers.ReviewPromptTargets.ReviewerBrief))
        {
            var before = brief.Records.Count;
            brief.Apply(patch);
            var records = brief.Records.Skip(before).ToList();
            if (records.All(r => r.Outcome == Layers.ReviewPromptPatchRecord.Applied))
                applied.Add(patch);
            // GitHub #179: a patch with an operation a guard refused carries only its applied operations to the reviewers.
            else if (records.All(r => r.Outcome is Layers.ReviewPromptPatchRecord.Applied or Layers.ReviewPromptPatchRecord.Refused)
                     && records.Any(r => r.Outcome == Layers.ReviewPromptPatchRecord.Applied))
                applied.Add(patch with
                {
                    Ops = patch.Ops.Where(op => !records.Any(r => r.Outcome == Layers.ReviewPromptPatchRecord.Refused && r.Op == op.Op && r.Anchor == op.Anchor))
                        .ToList(),
                });
        }

        return (applied, brief.Entry());
    }

    /// <summary>GitHub #176: one line for the packs summary: per prompt, how many patch operations applied, and every conflict.</summary>
    private static string PatchSummary(ReviewWalk walk)
    {
        if (Layers.ReviewConfigBundleStamp.Read(walk.Run.ConfigBundles) is not { Prompts: { Count: > 0 } prompts } stamp)
            return "";
        var parts = prompts.Where(p => p.Patches.Count > 0)
            .Select(p => $"{p.Target} {p.Patches.Count(r => r.Outcome == Layers.ReviewPromptPatchRecord.Applied)} applied"
                + (p.Conflict ? $", {p.Patches.Count(r => r.IsConflict)} conflict" : "")
                + (p.Patches.Any(r => r.Outcome == Layers.ReviewPromptPatchRecord.Refused)
                    ? $", {p.Patches.Count(r => r.Outcome == Layers.ReviewPromptPatchRecord.Refused)} refused by guards" : "")).ToList();
        if (parts.Count == 0)
            return "";
        var line = $"Prompt patches: {string.Join("; ", parts)}";
        // GitHub #179: each operation a guard refused, with the guard and the layers.
        if (stamp.GuardLine(Layers.ReviewGuardKinds.Prompts) is { Length: > 0 } guardLine)
            line += $"\n{guardLine}";
        return stamp.PromptConflicts is { Count: > 0 } conflicts
            ? $"{line}\nPrompt patch conflicts (the run uses the last good prompt): {string.Join(" | ", conflicts)}"
            : line;
    }

    internal static async Task<(string Content, PackRef Ref)> ComposePackAsync(ReviewWalk walk, ReviewGroup group,
        IReadOnlyDictionary<string, ReviewCheck> checks, string prefix, IReadOnlyList<ReviewPromptSpan> spans,
        string instructions, DeltaScope? checkScope, int budgetTokens, CancellationToken ct, ReviewPackDiff? packDiff = null,
        ReviewContextPlanPack? plan = null, IReadOnlyList<ReviewPromptSpan>? instructionSpans = null, string? packageSources = null,
        string? configBaseline = null, IReadOnlyDictionary<string, ReviewPackShard>? shards = null)
    {
        var suffix = Suffix(group, checks, packDiff, plan, shards);
        var evidence = checkScope is null ? null : await CheckEvidenceAsync(walk, checkScope, checks[group.CheckIds.Single()], budgetTokens, ct);
        // GitHub #295: the group's share of the diff the shared budget cut to hunk headers (a replica gets its original's).
        var shardSection = packDiff is not null && shards?.GetValueOrDefault(group.SettingsGroupKey) is { } shard && !group.Shadow
            ? ReviewPackShards.Section(shard, packDiff)
            : "";
        // GitHub #232: the group's first-party package sources follow the shared prefix (and the check's own evidence).
        // GitHub #268: then, for a group that runs a review-config check on a later push, the review configuration against the base.
        var checkPrefix = prefix + evidence?.Text + packageSources + configBaseline + shardSection;
        var content = checkPrefix + suffix + instructions;
        var packSpans = new List<ReviewPromptSpan>(spans);
        if (evidence is not null)
            packSpans.Add(new("check-context", prefix.Length, evidence.Text.Length));
        if (!string.IsNullOrEmpty(packageSources))
            packSpans.Add(new("package-sources", prefix.Length + (evidence?.Text.Length ?? 0), packageSources.Length));
        if (!string.IsNullOrEmpty(configBaseline))
            packSpans.Add(new("review-config-baseline", prefix.Length + (evidence?.Text.Length ?? 0) + (packageSources?.Length ?? 0),
                configBaseline.Length));
        if (shardSection.Length > 0)
            packSpans.Add(new(ReviewPackShards.SpanSource, checkPrefix.Length - shardSection.Length, shardSection.Length));
        packSpans.Add(new("checks", checkPrefix.Length, suffix.Length));
        var policyStart = checkPrefix.Length + suffix.Length;
        if (instructionSpans is not { Count: > 0 })
            packSpans.Add(new("policy", policyStart, instructions.Length));
        else
        {
            // GitHub #176 point 4: the pack artifact shows who wrote each anchored or patched section of the reviewer instructions.
            var cursor = 0;
            foreach (var section in instructionSpans.OrderBy(s => s.Start))
            {
                if (section.Start > cursor)
                    packSpans.Add(new("policy", policyStart + cursor, section.Start - cursor));
                packSpans.Add(section with { Start = policyStart + section.Start });
                cursor = section.Start + section.Length;
            }

            if (instructions.Length > cursor)
                packSpans.Add(new("policy", policyStart + cursor, instructions.Length - cursor));
        }
        return (content, new(group.Key, Sha(content), content.Length / 4) { Spans = packSpans, Units = evidence?.Units });
    }

    private static async Task<ReviewRankedContext> CheckEvidenceAsync(ReviewWalk walk, DeltaScope scope, ReviewCheck check,
        int budgetTokens, CancellationToken ct)
    {
        const string unitHeading = "\n## Ranked head units\n\n";
        const string diffHeading = "\n\n## Check diff\n\n";
        const string truncation = "\n[truncated]\n";
        var overhead = unitHeading.Length + diffHeading.Length + truncation.Length + 2;
        var unitBudget = Math.Min(budgetTokens * 3 / 4, budgetTokens - (overhead + 3) / 4);
        var ranked = await ReviewVerifyUnits.RankAsync(walk, scope, check, null, new(unitBudget, 100), ct);
        var sections = ReviewDiffAnchors.Sections(await walk.DiffAsync(scope, ct));
        var selectedPaths = ranked.Units.Select(unit => unit.Path).ToHashSet(StringComparer.Ordinal);
        var patches = sections.Where(section => selectedPaths.Contains(section.Key) || MatchesContextPath(check, section.Key, section.Value))
            .Select(section => section.Value).ToArray();
        if (patches.Length == 0 && ranked.Units.Count == 0
            && check.Triggers.Globs.Count + check.Triggers.Languages.Count + check.Triggers.Symbols.Count == 0)
            patches = sections.Values.ToArray();

        var context = (ranked.Text.Length > 0 ? unitHeading : "") + ranked.Text + diffHeading;
        var room = budgetTokens * 4 - context.Length - 2;
        var diff = ReviewDiffWindow.Build(string.Concat(patches), room).Text;
        if (diff.Length > room)
            diff = diff[..(room - truncation.Length)] + truncation;
        return ranked with { Text = context + diff + "\n\n" };
    }

    /// <summary>GitHub #222: the whole pull request's dependency graph, or empty when the host reads no files. Failures are warnings.</summary>
    private static async Task<DependencyGraphReport> DependencySectionAsync(ReviewWalk walk, CancellationToken ct)
    {
        if (!walk.Host.Capabilities.CanReadFiles)
            return DependencyGraphReport.Empty;
        try
        {
            var files = await walk.Host.ListChangedFilesAsync(walk.Binding.Target, walk.WholeRange, ct);
            var restore = walk.Services.GetService<IDependencyGraphRestore>()
                ?? NuGetSandboxRestore.From(walk.Services.GetService<IOptions<ReviewSettings>>()?.Value.DependencyGraph);
            return await ReviewDependencyGraph.CollectAsync(walk.Host, walk.Binding.Target, walk.WholeRange, files, restore, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // A bad manifest or a restore that throws must not fail the review. The diff is still reviewed.
            walk.Warnings.Add("Dependency graph: " + ex.Message);
            return DependencyGraphReport.Empty;
        }
    }

    /// <summary>
    /// GitHub #253: package repos are read on their own code host (<see cref="CodeHostRouter.ResolveRelatedRepo"/>), so a local eval
    /// case's packages resolve as a live run's do. With no host id given, the repo's <c>PackageSources</c> entry names it, if any.
    /// </summary>
    internal static ReviewPackageSources.PackageRepoBinder? PackageRepoBinder(ReviewWalk walk)
    {
        if (walk.Services.GetService<CodeHostRouter>() is not { } router)
            return null;
        var sources = walk.Policy.ForRepo(walk.Run.Subject.Repo).Policy.PackageSources ?? [];
        return (repo, hostId) => router.ResolveRelatedRepo(repo,
            hostId ?? sources.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s.Host)
                && string.Equals(s.Repo.Trim(), repo, StringComparison.OrdinalIgnoreCase))?.Host,
            walk.Binding);
    }

    /// <summary>GitHub #232: the change's first-party packages mapped to their source, or none. Failures are warnings.</summary>
    private static async Task<IReadOnlyList<ResolvedPackageSource>> PackageSourcesAsync(ReviewWalk walk, CancellationToken ct)
    {
        var sources = walk.Policy.ForRepo(walk.Run.Subject.Repo).Policy.PackageSources;
        if (sources is not { Count: > 0 } || !walk.Host.Capabilities.CanReadFiles)
            return [];
        try
        {
            var files = await walk.Host.ListChangedFilesAsync(walk.Binding.Target, walk.WholeRange, ct);
            return await ReviewPackageSources.ResolveAsync(walk.Host, walk.Binding.Target, walk.WholeRange.HeadSha, walk.WholeRange.BaseSha,
                files, sources, ct, walk.Warnings, PackageRepoBinder(walk));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // A package source that cannot be resolved must not fail the review. The change is still reviewed.
            walk.Warnings.Add("Package sources: " + ex.Message);
            return [];
        }
    }

    /// <summary>GitHub #95: the walk's cached shipped ranges. The first caller resolves them; later callers reuse that list.</summary>
    private static Task<IReadOnlyList<ShippedRange>> ShippedRangesAsync(ReviewWalk walk, CancellationToken ct) =>
        walk.TemplateBumpRangesAsync(ct);

    /// <summary>CARD-2280: <c>kind: regex</c> is evaluated in code. Select does not ask a model whether it applies.</summary>
    internal static bool EvaluatedInCode(ReviewCheck check) =>
        string.Equals(check.Kind, ReviewCheck.RegexKind, StringComparison.Ordinal);

    public static string AppliesName(string checkId) =>
        "applies_" + new string(checkId.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_').ToArray());

    /// <summary>The checks select picked in this iteration, from the catalogue.</summary>
    public static async Task<IReadOnlyList<ReviewCheck>> SelectedChecksAsync(ReviewWalk walk, CancellationToken ct)
    {
        var ids = ReviewWalk.Output<SelectOutput>(walk.LatestOf(ReviewWorkflowSteps.SelectChecks))?.Selected ?? [];
        var checks = (await walk.ChecksAsync(ct)).Checks.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        return ids.Select(id => checks.GetValueOrDefault(id)).OfType<ReviewCheck>().ToList();
    }

    /// <summary>
    /// Pull-request files, then every file of a resolved comparison. A path already present keeps the pull-request object.
    /// A failed compare, a missing comparison, and a bump past the cap contribute no paths.
    /// </summary>
    internal static IReadOnlyList<CodeHostChangedFile> FilesForSelection(
        IReadOnlyList<CodeHostChangedFile> pullRequestFiles,
        IReadOnlyList<ShippedRange> ranges)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var files = new List<CodeHostChangedFile>(pullRequestFiles.Count);
        foreach (var file in pullRequestFiles)
        {
            if (seen.Add(file.Path))
                files.Add(file);
        }

        foreach (var range in ranges)
        {
            if (range.OverCap || range.Failure is not null || range.Comparison is null)
                continue;
            foreach (var file in range.Comparison.Files)
            {
                if (seen.Add(file.Path))
                    files.Add(file);
            }
        }

        return files;
    }

    /// <summary>
    /// The first trigger that matches, or null. A check with no triggers is always a candidate; tags
    /// match the run's categories, symbols are matched as text in the diff. Embedding similarity
    /// (design 4.4 step 1) comes later.
    /// </summary>
    public static string? Trigger(ReviewCheck check, IReadOnlyList<CodeHostChangedFile> files, IReadOnlySet<string> languages,
        IReadOnlySet<string> tags, string diff)
    {
        var t = check.Triggers;
        if (t.IsEmpty)
            return "no triggers: always a candidate";
        if (t.Globs.Count > 0)
        {
            var matcher = new Matcher(StringComparison.OrdinalIgnoreCase);
            matcher.AddIncludePatterns(t.Globs);
            if (files.FirstOrDefault(f => matcher.Match(f.Path).HasMatches) is { } file)
                return $"glob matched {file.Path}";
        }

        if (t.Languages.FirstOrDefault(languages.Contains) is { } language)
            return $"language {language}";
        if (t.Tags.FirstOrDefault(tags.Contains) is { } tag)
            return $"tag {tag}";
        if (t.Symbols.FirstOrDefault(s => diff.Contains(s, StringComparison.Ordinal)) is { } symbol)
            return $"symbol {symbol.Trim()}";
        return null;
    }

    internal static bool MatchesContextPath(ReviewCheck check, string path, string? diff)
    {
        var matcher = new Matcher(StringComparison.Ordinal);
        matcher.AddIncludePatterns(check.Triggers.Globs);
        return MatchesLanguage(check, path) || matcher.Match(path).HasMatches
            || (diff is not null && check.Triggers.Symbols.Any(symbol => diff.Contains(symbol, StringComparison.Ordinal)));
    }

    internal static bool MatchesLanguage(ReviewCheck check, string path) =>
        Languages.TryGetValue(Path.GetExtension(path), out var language)
        && check.Triggers.Languages.Contains(language, StringComparer.OrdinalIgnoreCase);

    /// <summary>The most left-out files a group's suffix names.</summary>
    internal const int MaxLeftOutForGroup = 10;

    /// <summary>GitHub #237: the most of an approved plan a reviewer pack carries.</summary>
    internal const int MaxApprovedPlanChars = 20_000;

    /// <summary>
    /// GitHub #161: a cheap relevance proxy for ranking pack diff files within a class, from the checks' own triggers (the same
    /// signals select matched on): per check, 2 when a trigger glob matches the path, 2 when a trigger symbol is in the file's diff,
    /// 1 when the file's language is a trigger language. #107's unit scoring needs the head files and a model, too costly for the
    /// shared prefix; per-check packs (<c>UnitsPerCheck</c>) already rank with it. Null without checks: rank by size alone.
    /// </summary>
    internal static Func<string, string, double>? Relevance(IReadOnlyCollection<ReviewCheck> checks)
    {
        if (checks.Count == 0)
            return null;
        var scored = checks.Select(check =>
        {
            Matcher? globs = null;
            if (check.Triggers.Globs.Count > 0)
            {
                globs = new Matcher(StringComparison.OrdinalIgnoreCase);
                globs.AddIncludePatterns(check.Triggers.Globs);
            }

            return (Check: check, Globs: globs);
        }).ToArray();
        return (path, diff) =>
        {
            var score = 0.0;
            foreach (var (check, globs) in scored)
            {
                if (globs?.Match(path).HasMatches == true)
                    score += 2;
                if (check.Triggers.Symbols.Any(symbol => symbol.Length > 0 && diff.Contains(symbol, StringComparison.Ordinal)))
                    score += 2;
                if (MatchesLanguage(check, path))
                    score += 1;
            }

            return score;
        };
    }

    /// <summary>
    /// GitHub #161: the files over the shared diff budget (not summarised) this group's checks point at, production first, then
    /// the rest by class; within a class, most relevant to the group's checks first.
    /// </summary>
    internal static IReadOnlyList<ReviewPackDiffFile> LeftOutFor(ReviewGroup group, IReadOnlyDictionary<string, ReviewCheck> checks,
        ReviewPackDiff? packDiff)
    {
        if (packDiff is null || !packDiff.LeftOut.Any())
            return [];
        var relevance = Relevance(group.CheckIds.Select(id => checks.GetValueOrDefault(id)).OfType<ReviewCheck>().ToList());
        if (relevance is null)
            return [];
        return packDiff.LeftOut
            .Select(file => (File: file, Score: relevance(file.Path, packDiff.Sections.GetValueOrDefault(file.Path) ?? "")))
            .Where(f => f.Score > 0)
            .OrderBy(f => ReviewFileClassifier.Rank(f.File.Class)).ThenByDescending(f => f.Score)
            .Select(f => f.File).Take(MaxLeftOutForGroup).ToList();
    }

    /// <summary>GitHub #210: a shadow check's record is never <c>Selected</c>; whether it is reviewed in shadow is <c>ShadowSelected</c>.</summary>
    private static CheckSelection Record(ReviewCheck check, double? p, bool selected, string reason) => check.IsShadow
        ? new(check.Id, check.Title, check.Category, check.Severity, p, false, reason, check.Layer, check.DerivedFrom) { Shadow = true, ShadowSelected = selected }
        : new(check.Id, check.Title, check.Category, check.Severity, p, selected, reason, check.Layer, check.DerivedFrom);

    /// <summary>
    /// The shared pack prefix and its ledger. GitHub #161: the <c>## Diff</c> section is <see cref="ReviewPackDiff"/>: ranked by
    /// file class and by relevance to <paramref name="selected"/> (every group's checks, so the prefix is the same for every group),
    /// with snapshots, fixtures and generated files as counts when the diff does not fit.
    /// </summary>
    internal static (string Prefix, List<ReviewPackLedgerEntry> Ledger, ReviewPackDiff? Diff) Prefix(ReviewWalk walk, DeltaScope scope,
        string? diff, IReadOnlyList<ReviewFinding> open, string? description, IReadOnlyList<(string Path, string Text)> wholeFiles,
        List<ReviewPromptSpan> spans, bool includeDiff, IReadOnlyCollection<ReviewCheck>? selected = null, ArchitectureReview? approvedPlan = null,
        IReadOnlyList<ReviewFinding>? deferred = null, ReviewPackBudget? packBudget = null)
    {
        var run = walk.Run;
        var subject = run.Subject;
        var text = new StringBuilder()
            .AppendLine("# Review context")
            .Append("Repo: ").Append(subject.Repo).Append(subject.PrNumber is { } n ? $" #{n}" : "").AppendLine()
            .Append("Title: ");
        AppendSource("pr-title", subject.Title);
        text.AppendLine().Append("Author: ").AppendLine(subject.AuthorLogin)
            .Append("Base: ").Append(subject.BaseRef).Append(' ').Append(walk.Iteration.BaseSha).Append("; head: ").Append(subject.HeadRef).Append(' ')
            .AppendLine(walk.Iteration.HeadSha)
            .Append("Round ").Append(run.Round).Append(", iteration ").Append(walk.Iteration.Iteration).Append(" (").Append(ReviewEvals.PackTrigger(walk.Iteration.Trigger))
            .Append("); scope: ").Append(scope.Description)
            // GitHub #327: why a round reviews the whole change (the head did not move, the last reviewed head is gone), so a reviewer knows.
            .AppendLine(scope.Note is { Length: > 0 } scopeNote ? $"; {scopeNote}" : "")
            .Append("Categories: ").AppendLine(string.Join(", ", run.Categories));
        if (run.BlastReach is { } reach)
        {
            text.Append("Blast radius (1-5): reach ").Append(reach).Append(", external contract ").Append(run.BlastExternalContract)
                .Append(", data ").Append(run.BlastData).Append(", rollback ").Append(run.BlastRollbackAtRelease).Append(", reversal ")
                .Append(run.BlastReversalAfterMonths).Append(", exposure ").Append(run.BlastExposure).AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(run.SteerPrompt))
        {
            text.Append("Human steer: ");
            AppendSource("model-evidence", run.SteerPrompt);
            text.AppendLine();
        }
        if (ReviewWalk.Output<BaseDriftOutput>(walk.LatestAnywhereOf("BaseDriftCheck", e => e.Outcome == "affected" && e.Iteration < walk.Iteration.Iteration))
                is { Steer: { Length: > 0 } steer }
            && walk.Iteration.Trigger == "base-moved")
        {
            text.Append("Base steer: ");
            AppendSource("model-evidence", steer);
            text.AppendLine();
        }

        var ledger = new List<ReviewPackLedgerEntry>();
        text.AppendLine().AppendLine("## Description");
        var shown = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
        if (shown is { Length: > ReviewCategorisation.MaxDescriptionChars })
            shown = shown[..ReviewCategorisation.MaxDescriptionChars] + " [truncated]";
        if (shown is null)
            text.AppendLine("(none)");
        else
        {
            AppendSource("pr-description", shown);
            text.AppendLine();
        }
        if (shown is not null)
            ledger.Add(Ledger(walk, "(pull request description)", "description",
                shown.EndsWith(" [truncated]", StringComparison.Ordinal) ? "the PR description, truncated" : "the PR description", shown.Length, true));

        if (approvedPlan is { PlanContent: { Length: > 0 } plan })
        {
            var at = approvedPlan.PlanRevision is { Length: > 0 } revision ? $" at revision {revision[..Math.Min(12, revision.Length)]}" : "";
            text.AppendLine().AppendLine("## Approved plan")
                .Append("Approved at the architecture stage by ").Append(approvedPlan.Actor).Append(" (").Append(approvedPlan.Reviewer).Append(") on ")
                .Append(approvedPlan.CreatedAt.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)).Append(": ")
                .Append(approvedPlan.PlanPath ?? "(plan)").Append(at).AppendLine(".")
                .AppendLine("Check that the change still matches this plan. Report a finding for any departure (a design, boundary, data change or scope the plan did not approve), naming the plan section.");
            AppendSource("model-evidence", plan.Length > MaxApprovedPlanChars ? plan[..MaxApprovedPlanChars] + "\n[truncated]" : plan);
            text.AppendLine();
            ledger.Add(Ledger(walk, approvedPlan.PlanPath ?? "(approved plan)", "approved-plan", "the plan approved at the architecture stage",
                Math.Min(plan.Length, MaxApprovedPlanChars), true));
        }

        text.AppendLine().AppendLine("## Outstanding findings");
        if (open.Count == 0)
            text.AppendLine("(none)");
        foreach (var finding in open)
        {
            text.Append("- ").Append(finding.Key).Append(" [").Append(finding.Severity).Append(", ").Append(finding.Status).Append("] ")
                .Append(finding.FilePath).Append(": ");
            AppendSource("model-evidence", finding.Title);
            text.AppendLine();
        }

        // GitHub #115: what the fix check found this iteration, so reviewers do not re-raise a fixed finding and can challenge a verdict.
        var fixCheck = ReviewFixVerifySteps.PackSection(ReviewFixVerifySteps.Report(walk));
        if (fixCheck.Length > 0)
            AppendSource("model-evidence", fixCheck);
        else if (open.Count > 0)
            text.AppendLine("To confirm a fix of one of these, or say it is still there, add an outstanding record: "
                + "one row per finding, `<finding-key> fixed|still-present [<detail>]`.");

        // GitHub #268: a deferred finding is settled for this pull request; listed so a later round does not restate it as new.
        if (deferred is { Count: > 0 })
        {
            text.AppendLine().AppendLine("## Deferred findings")
                .AppendLine("Raised in an earlier round and deferred by the author: do not raise them again. A new finding on the same file and "
                    + "setting must say what changed since.");
            foreach (var finding in deferred)
            {
                text.Append("- ").Append(finding.Key).Append(" [").Append(finding.Severity).Append("] ").Append(finding.FilePath).Append(": ");
                AppendSource("model-evidence", finding.Title);
                text.AppendLine();
            }
        }

        if (!includeDiff)
            return (text.AppendLine().ToString(), ledger, null);

        text.AppendLine().AppendLine("## Changed files");
        foreach (var file in scope.Files)
            text.AppendLine(ReviewIntake.FileLine(file));

        // GitHub #327: the budgets come from the repo and the pack tier this change's size falls in.
        var budgets = packBudget ?? PackBudget(walk, scope, diff);
        var budget = (int)Math.Min((long)Math.Max(1, budgets.DiffTokens) * 4, int.MaxValue);
        var sections = ReviewDiffAnchors.Sections(diff);
        // GitHub #295: a whole diff within FullDiffTokens (per repo, layer or run) goes whole to every group.
        var fullDiff = (long)Math.Max(0, budgets.FullDiffTokens) * 4;
        var scopePaths = scope.Files.Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
        if (fullDiff > budget && sections.Where(s => scopePaths.Contains(s.Key)).Sum(s => (long)s.Value.Length) <= fullDiff)
            budget = (int)Math.Min(fullDiff, int.MaxValue);
        text.AppendLine().AppendLine("## Diff");
        if (budgets.Tier is { } tier)
            text.Append("Diff budget: ").Append(budgets.DiffTokens.ToString(System.Globalization.CultureInfo.InvariantCulture))
                .Append(" tokens, the pack tier for changes of ").Append(tier.ToString(System.Globalization.CultureInfo.InvariantCulture))
                .Append(" tokens or more (this change: about ").Append(budgets.ChangedTokens.ToString(System.Globalization.CultureInfo.InvariantCulture))
                .AppendLine(" tokens)");
        if (diff is null)
            text.AppendLine("(the code host will not render this diff; review from the file list)");
        // GitHub #161: ranked and summarised by file class, as the decision window is (#138), not first fit in path order.
        var packDiff = ReviewPackDiff.Build(scope.Files.Select(f => f.Path).ToList(), sections, budget,
            walk.Services.GetService<ReviewFileClassifier>(), Relevance(selected ?? []));
        foreach (var part in packDiff.Parts)
        {
            if (part.Source is { } source)
                AppendSource(source, part.Text);
            else
                text.Append(part.Text);
        }

        foreach (var file in packDiff.Files)
        {
            ledger.Add(new ReviewPackLedgerEntry
            {
                Id = Guid.NewGuid(),
                RunId = run.Id,
                Iteration = walk.Iteration.Iteration,
                Path = file.Path.Length <= 1000 ? file.Path : file.Path[..1000],
                Source = "diff",
                Reason = file.Reason,
                Score = 1.0,
                Tokens = file.Chars / 4,
                Included = file.State == ReviewPackDiffState.Full,
            });
        }

        if (wholeFiles.Count > 0)
        {
            text.AppendLine().AppendLine("## Whole changed files (at the head)");
            foreach (var (path, content) in wholeFiles)
            {
                text.AppendLine().Append("### ").AppendLine(path).AppendLine("```");
                AppendSource("file", content.TrimEnd());
                text.AppendLine().AppendLine("```");
                ledger.Add(Ledger(walk, path, "file", "whole file under PackWholeFileMaxChars", content.Length, true));
            }
        }

        return (text.ToString(), ledger, packDiff);

        void AppendSource(string source, string value)
        {
            spans.Add(new(source, text.Length, value.Length));
            text.Append(value);
        }
    }

    /// <summary>GitHub #295: one pack ledger row (source <c>diff-shard</c>) per file a group's share of the diff holds whole, naming the group.</summary>
    private static IEnumerable<ReviewPackLedgerEntry> ShardLedger(ReviewWalk walk, IEnumerable<ReviewPackShard> shards, ReviewPackDiff? packDiff)
    {
        if (packDiff is null)
            return [];
        var files = packDiff.Files.GroupBy(f => f.Path, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        return shards.SelectMany(shard => shard.Paths.Select(path => new ReviewPackLedgerEntry
        {
            Id = Guid.NewGuid(),
            RunId = walk.Run.Id,
            Iteration = walk.Iteration.Iteration,
            Path = path.Length <= 1000 ? path : path[..1000],
            Source = "diff-shard",
            Reason = $"{ReviewFileClassifier.Label(files[path].Class)} file, changed; over the shared diff budget, whole in the {shard.GroupKey} group's pack",
            Score = 1.0,
            Tokens = files[path].Chars / 4,
            Included = true,
        })).ToList();
    }

    /// <summary>
    /// GitHub #172: one pack ledger row per context-plan entry (source <c>context-plan</c>): the decision, the rule or model that
    /// chose it and its reason; included when the pack holds the file in full or as a snippet.
    /// </summary>
    private static IEnumerable<ReviewPackLedgerEntry> PlanLedger(ReviewWalk walk, ReviewContextPlanOutput plan, ReviewContextPlanPack pack) =>
        PrefetchLedger(walk, plan, pack).Concat(plan.PlanLedger.Select(entry =>
        {
            var reason = $"{entry.DecisionName} ({entry.By}): {entry.Reason}";
            return new ReviewPackLedgerEntry
            {
                Id = Guid.NewGuid(),
                RunId = walk.Run.Id,
                Iteration = walk.Iteration.Iteration,
                Path = entry.Path.Length <= 1000 ? entry.Path : entry.Path[..1000],
                Source = "context-plan",
                Reason = reason.Length <= 1000 ? reason : reason[..1000],
                Score = ReviewContextPlanner.Priority(entry),
                Tokens = entry.Tokens,
                Included = pack.Held.Contains(entry.Path),
            };
        }));

    /// <summary>
    /// GitHub #275: one pack ledger row per prefetched (or listed) file and group (source <c>context-prefetch</c>): the group, where it went,
    /// the decision, who chose it and why.
    /// </summary>
    private static IEnumerable<ReviewPackLedgerEntry> PrefetchLedger(ReviewWalk walk, ReviewContextPlanOutput plan, ReviewContextPlanPack pack)
    {
        if (plan.Prefetch is not { } prefetch)
            yield break;
        foreach (var group in prefetch.Groups)
        {
            var rows = prefetch.PlacedFor(group.Group).Select(p => (p.Item, p.Placement, Held: pack.Prefetched.Contains(p.Item.Path)))
                .Concat(group.Listed.Select(i => (Item: i, Placement: "listed", Held: false)));
            foreach (var (item, placement, held) in rows)
            {
                var reason = $"{group.Group} ({placement}): {item.DecisionName} ({item.By}): {item.Reason}";
                yield return new ReviewPackLedgerEntry
                {
                    Id = Guid.NewGuid(),
                    RunId = walk.Run.Id,
                    Iteration = walk.Iteration.Iteration,
                    Path = item.Path.Length <= 1000 ? item.Path : item.Path[..1000],
                    Source = "context-prefetch",
                    Reason = reason.Length <= 1000 ? reason : reason[..1000],
                    Score = item.Score,
                    Tokens = item.Tokens,
                    Included = held,
                };
            }
        }
    }

    private static ReviewPackLedgerEntry Ledger(ReviewWalk walk, string path, string source, string reason, int chars, bool included) => new()
    {
        Id = Guid.NewGuid(),
        RunId = walk.Run.Id,
        Iteration = walk.Iteration.Iteration,
        Path = path.Length <= 1000 ? path : path[..1000],
        Source = source,
        Reason = reason,
        Score = 1.0,
        Tokens = chars / 4,
        Included = included,
    };

    /// <summary>GitHub #71: changed files (not deleted) at most <c>PackWholeFileMaxChars</c> long, read at the head; none when off.</summary>
    private static async Task<IReadOnlyList<(string Path, string Text)>> WholeFilesAsync(ReviewWalk walk, DeltaScope scope, ReviewPackBudget? packBudget,
        CancellationToken ct)
    {
        var max = walk.Policy.PackWholeFileMaxChars;
        if (max <= 0 || !walk.Host.Capabilities.CanReadFiles)
            return [];
        var files = new List<(string, string)>();
        var budget = (int)Math.Min((long)Math.Max(1, packBudget?.DiffTokens ?? walk.Policy.PackDiffTokenBudget) * 4, int.MaxValue);
        foreach (var file in scope.Files.Where(f => f.Status != CodeHostFileStatus.Deleted))
        {
            string? text;
            try
            {
                text = await walk.Host.ReadFileAsync(walk.Binding.Target, walk.Iteration.HeadSha ?? walk.HeadSha, file.Path, ct);
            }
            catch (CodeHostException)
            {
                continue;
            }

            if (text is null || text.Length > max || text.Length > budget)
                continue;
            files.Add((file.Path, text));
            budget -= text.Length;
        }

        return files;
    }

    internal static string Suffix(ReviewGroup group, IReadOnlyDictionary<string, ReviewCheck> checks, ReviewPackDiff? packDiff = null,
        ReviewContextPlanPack? plan = null, IReadOnlyDictionary<string, ReviewPackShard>? shards = null)
    {
        var text = new StringBuilder().AppendLine().Append("# Reviewer group: ").Append(group.Key).Append(" (").Append(Header(group))
            .AppendLine(")");
        foreach (var id in group.CheckIds)
        {
            if (!checks.TryGetValue(id, out var check))
                continue;
            text.Append(CheckBlock(check));
        }

        // GitHub #172: the files only this group's checks declared, held by the context plan in this group's tail.
        if (plan?.GroupTails.GetValueOrDefault(group.SettingsGroupKey) is { Length: > 0 } tail)
            text.Append(tail);

        // GitHub #161: the shared diff is ranked for every group at once; the suffix, already per group, names the files left out
        // of it that this group's checks point at, most relevant first, so the reviewer knows what to open. GitHub #172: a file the
        // context plan holds is not left out.
        var held = plan?.HeldFor(group.SettingsGroupKey);
        // GitHub #295: a file whole in this group's share is not left out; one whole in another group's pack says so.
        var own = group.Shadow ? null : shards?.GetValueOrDefault(group.SettingsGroupKey);
        var holders = (shards?.Values ?? []).SelectMany(s => s.Paths.Select(p => (Path: p, s.GroupKey)))
            .GroupBy(h => h.Path, StringComparer.Ordinal).ToDictionary(h => h.Key, h => h.First().GroupKey, StringComparer.Ordinal);
        var relevant = LeftOutFor(group, checks, packDiff)
            .Where(f => (held is null || !held.Contains(f.Path)) && own?.Paths.Contains(f.Path, StringComparer.Ordinal) != true).ToList();
        if (relevant.Count > 0)
        {
            text.AppendLine().AppendLine("## Left out of the diff, relevant to these checks (open them to review)");
            foreach (var file in relevant)
                text.Append("- ").Append(file.Path).Append(" (").Append(ReviewFileClassifier.Label(file.Class))
                    .AppendLine(holders.TryGetValue(file.Path, out var holder)
                        ? $", {(file.State == ReviewPackDiffState.Outlined ? "outlined" : "hunk headers")} only here; whole in the {holder} group's pack)"
                        : file.State == ReviewPackDiffState.Headers ? ", hunk headers only)"
                        : file.State == ReviewPackDiffState.Outlined ? ", outlined only)" : ")");
        }

        text.AppendLine().AppendLine("# Output contract")
            .AppendLine("Answer with one ABF review-findings/1.0 document (docs/specs/block-format/v1.md section 7.1).")
            .AppendLine("List every assigned check in the checks record with pass, finding, n/a or unverified:")
            .AppendLine(string.Join(", ", group.CheckIds))
            .AppendLine("Each finding anchors on one verbatim line of code at the reviewed head. Do not re-report the outstanding findings.");
        return text.ToString();
    }

    /// <summary>GitHub #181: one check as a reviewer pack holds it: its heading, then each model section but the selector.</summary>
    internal static string CheckBlock(ReviewCheck check)
    {
        var text = new StringBuilder().AppendLine().Append("## Check ").Append(check.Id).Append(" [").Append(check.Severity.ToString().ToLowerInvariant())
            .Append("]: ").AppendLine(check.Title);
        foreach (var section in check.ModelSections.Where(s => s.Name != "Selector"))
            text.Append("### ").AppendLine(section.Name).AppendLine(section.Body);
        return text.ToString();
    }

    /// <summary>
    /// GitHub #143: what the reviewer-group header line says about the model. A group on the severity rule keeps the text it
    /// always had (<c>deep tier</c>), so its pack and pack hash are unchanged; a chosen model names itself and its source:
    /// <c>cheap tier, from check</c>, <c>chain completions-cheap, from folder</c>, <c>profile codex, deep tier, from category</c>.
    /// </summary>
    internal static string Header(ReviewGroup group)
    {
        if (group.Route is not { IsSeverity: false } route)
            return $"{group.Tier} tier";
        return route.Kind switch
        {
            ReviewModelChoice.TierKind => $"{route.Name} tier, from {route.Source}",
            ReviewModelChoice.ProfileKind => $"profile {route.Name}, {group.Tier} tier, from {route.Source}",
            _ => $"{route.Kind} {route.Name}, from {route.Source}",
        };
    }

    private static string Sha(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
}
