using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #160: gathers the policy layers for one run (or a preview) and resolves them with
/// <see cref="ReviewPolicyLayering"/>: the instance settings (with their <c>Review:Policy:Repos</c> entry), then the stored
/// org layer (repo owner), team layer (the given team, else the repo's layer team), graph layers (workflow name, then revision
/// id), the repo's <c>.antiphon/review/policy.yaml</c> at the base SHA (its <c>policy</c>, then each matching
/// <c>policyPaths</c> entry), and the run overrides. Everything but the instance is read per call, so a change applies to the
/// next run without a restart. GitHub #196: then the change's risk tier (<see cref="ReviewRiskTiers"/>), whose policy block is a
/// layer after the repo file.
/// GitHub #160 follow-up: with <c>Review:Layers:PolicyEdits</c> <c>pull-request</c>, the stored org layer is not read when the org bundle
/// is configured, nor the stored team layer when the team has a bundle: the bundle's <c>policy.yaml</c> at its pinned commit is that
/// layer, and the stored copy is the policy editor's (<see cref="ReviewPolicyService"/> opens a pull request on the bundle with it).
/// </summary>
public sealed class ReviewPolicyResolver(
    IOptions<ReviewPolicySettings> policy,
    CodeHostRouter router,
    IReviewPolicyStore? store = null,
    ReviewTriggerSnapshot? triggers = null,
    ILogger<ReviewPolicyResolver>? logger = null,
    ReviewFileClassifier? classifier = null,
    IOptions<ReviewSettings>? review = null,
    ReviewActivationEvalContext? activation = null)
{
    /// <summary>What a resolution reads: the run's repo, base, changed paths, workflow, team and overrides.</summary>
    /// <param name="Team">An explicit <c>org/team</c>; null looks up the repo's layer team when any team layer is stored.</param>
    /// <param name="RepoFileContent">The repo file's text for a preview; null reads it at <paramref name="BaseSha"/>.</param>
    /// <param name="Bundles">GitHub #174: the run's layer bundles; each org, team and facet bundle's <c>policy.yaml</c> is a layer
    /// after the stored layer of the same scope (org bundle after the stored org layer, team bundle after the stored team layer,
    /// facets after the team), before the graph layers.</param>
    /// <param name="Labels">GitHub #196: the PR's labels, which instance label rules map to a risk tier.</param>
    public sealed record Context(ReviewHost Host, string Repo, string? RepositoryKey = null, int? PrNumber = null, string? BaseRef = null,
        string? HeadRef = null, string? BaseSha = null, IReadOnlyList<string>? ChangedPaths = null, string? WorkflowName = null,
        Guid? WorkflowRevisionId = null, JsonObject? RunOverrides = null, bool MayLowerGates = false, string? Team = null,
        string? RepoFileContent = null, IReadOnlyList<Layers.ReviewBundle>? Bundles = null, IReadOnlyList<string>? Labels = null);

    public ReviewPolicySettings Instance => policy.Value;

    public async Task<ReviewResolvedPolicy> ResolveAsync(Context context, CancellationToken ct)
    {
        var notes = new List<string>();
        var layers = new List<ReviewPolicyLayerInput>();
        var stored = store is null ? [] : await store.ListAsync(ct);
        if (activation?.Policy is { } replacement)
        {
            var layersAtStart = stored.Where(layer => layer.Scope != replacement.Scope || layer.Key != replacement.Key).ToList();
            if (replacement.PolicyJson is { } json)
            {
                var previous = stored.FirstOrDefault(layer => layer.Scope == replacement.Scope && layer.Key == replacement.Key);
                layersAtStart.Add(new ReviewPolicyLayer
                {
                    Scope = replacement.Scope, Key = replacement.Key, PolicyJson = json, Revision = (previous?.Revision ?? 0) + 1,
                });
            }
            stored = layersAtStart;
        }
        // GitHub #196: the risk-tier path declarations of the repo file and the bundles, and the changed production files they are
        // decided over (also what policyPaths appliesWhen: all reads).
        var declarations = new List<ReviewRiskTierDeclaration>();
        var changed = context.ChangedPaths ?? [];
        var counted = ReviewRiskTiers.CountedFiles(changed, classifier ?? ReviewFileClassifier.Default);

        AddStored(ReviewPolicyLayering.OrgLayer, ReviewTriggerSnapshot.Owner(context.Repo).ToLowerInvariant());
        AddBundles(Layers.ReviewLayerKinds.Org, ReviewPolicyLayering.OrgLayer);
        var team = context.Team is { } given ? ReviewTriggerSnapshot.NormalizeTeam(given)
            : stored.Any(l => l.Scope == ReviewPolicyLayering.TeamLayer) ? await LayerTeamAsync(context, ct) : null;
        if (team is not null)
            AddStored(ReviewPolicyLayering.TeamLayer, team);
        AddBundles(Layers.ReviewLayerKinds.Team, ReviewPolicyLayering.TeamLayer);
        AddBundles(Layers.ReviewLayerKinds.Facet, ReviewPolicyLayering.FacetLayer);
        if (!string.IsNullOrWhiteSpace(context.WorkflowName))
            AddStored(ReviewPolicyLayering.GraphLayer, context.WorkflowName.Trim());
        if (context.WorkflowRevisionId is { } revisionId)
            AddStored(ReviewPolicyLayering.GraphLayer, revisionId.ToString());

        var content = context.RepoFileContent ?? await ReadRepoFileAsync(context, notes, ct);
        if (content is not null)
        {
            var file = ReviewTriggerRepoFile.ParsePolicy(content);
            var at = context.RepoFileContent is not null ? "preview" : Short(context.BaseSha);
            if (file.Problem is { } problem)
                notes.Add($"repo {ReviewTriggerRepoFile.Path}@{at} was left out: {problem}");
            // GitHub #197: what the file's reader passed over (an unknown entry key) is a warning, not a failure.
            notes.AddRange(file.Warnings.Select(w => $"repo {ReviewTriggerRepoFile.Path}@{at}: {w}"));
            if (file.Policy is { } repoPolicy)
                layers.Add(new(ReviewPolicyLayering.RepoLayer, context.Repo, repoPolicy, Detail: $"repo {ReviewTriggerRepoFile.Path}@{at}"));
            for (var i = 0; i < file.Paths.Count; i++)
            {
                var entry = file.Paths[i];
                if (entry.Applies(changed, counted))
                    layers.Add(new(ReviewPolicyLayering.RepoLayer, $"{context.Repo}:policyPaths[{i}]", entry.Policy,
                        Detail: entry.Detail($"repo policyPaths[{i}]")) { Label = entry.Label });
            }

            for (var i = 0; i < file.RiskTiers.Count; i++)
                declarations.Add(ReviewRiskTierDeclaration.Of(file.RiskTiers[i], ReviewPolicyLayering.RepoLayer, $"repo riskTiers[{i}]"));
        }

        // CARD-2337: the path bundle's policy.yaml is a repo-scoped layer after the repo file and before the risk tier.
        AddBundles(Layers.ReviewLayerKinds.Path, ReviewPolicyLayering.RepoLayer);

        // GitHub #196: the risk tier's policy block goes after the repo file, before the repo's guards and the run overrides.
        var tierIndex = layers.Count;

        // GitHub #179: the repo layer's own layer.yaml guards bind the run's overrides.
        if ((context.Bundles ?? []).FirstOrDefault(b => b.Kind == Layers.ReviewLayerKinds.Repo) is { } repoBundle
            && repoBundle.Layer().Guards.Policy is { Count: > 0 } repoGuards)
            layers.Add(new(ReviewPolicyLayering.RepoLayer, $"{repoBundle.Label}:guards", new JsonObject(), Detail: $"{repoBundle.Label} guards")
                { Guards = repoGuards });

        if (context.RunOverrides is { Count: > 0 } overrides)
            layers.Add(new(ReviewPolicyLayering.RunLayer, "overrides", overrides, Strict: true, MayLowerGates: context.MayLowerGates,
                Detail: "run overrides"));

        var resolved = ReviewPolicyLayering.Resolve(policy.Value, context.Repo, layers);
        resolved = WithRiskTier(resolved, context, layers, tierIndex, declarations, counted, notes);
        return notes.Count == 0 ? resolved : resolved with { Warnings = [.. notes, .. resolved.Warnings] };

        void AddBundles(string kind, string scope)
        {
            foreach (var bundle in (context.Bundles ?? []).Where(b => b.Kind == kind))
                layers.AddRange(BundleLayers(bundle, scope, changed, notes, declarations, counted));
        }

        void AddStored(string scope, string key)
        {
            if (stored.FirstOrDefault(l => l.Scope == scope && l.Key == key) is not { } layer)
                return;
            // GitHub #160 follow-up: a stored org or team layer the bundle owns is the editor's copy; the bundle's policy.yaml is the layer.
            if (review?.Value.Layers?.PolicyBundle(scope, key) is not null)
                return;
            JsonObject? tree = null;
            try
            {
                tree = JsonNode.Parse(layer.PolicyJson) as JsonObject;
            }
            catch (System.Text.Json.JsonException)
            {
            }

            if (tree is null)
            {
                notes.Add($"{scope} {key} r{layer.Revision} was left out: its stored policy is not a JSON object.");
                return;
            }
            layers.Add(new(scope, key, tree, layer.Revision, Detail: $"{scope} {key} r{layer.Revision}"));
        }
    }

    /// <summary>
    /// GitHub #174: a bundle's policy layers: its <c>policy.yaml</c> (the repo file's shape: <c>policy</c>, then each <c>policyPaths</c>
    /// entry a changed file matches). GitHub #179: then its <c>layer.yaml</c> policy guards, which bind every layer after it.
    /// CARD-2542: <see cref="StoredOnlyKeys"/> in the file are left out of its layers, each with a warning in <paramref name="notes"/>.
    /// </summary>
    /// <param name="declarations">GitHub #196: collects the file's top-level <c>riskTiers</c> declarations, with <paramref name="scope"/> as their source.</param>
    /// <param name="counted">GitHub #196: the changed production files a <c>policyPaths</c> entry with <c>appliesWhen: all</c> reads.</param>
    public static IReadOnlyList<ReviewPolicyLayerInput> BundleLayers(Layers.ReviewBundle bundle, string scope, IReadOnlyList<string> changedPaths,
        List<string> notes, List<ReviewRiskTierDeclaration>? declarations = null, IReadOnlyList<string>? counted = null)
    {
        var layers = new List<ReviewPolicyLayerInput>();
        if (bundle.File(Layers.ReviewBundleLayout.PolicyFile) is { } text)
        {
            var file = ReviewTriggerRepoFile.ParsePolicy(text);
            var detail = $"{bundle.Label} {Layers.ReviewBundleLayout.PolicyFile}";
            if (file.Problem is { } problem)
                notes.Add($"{detail} was left out: {problem}");
            notes.AddRange(file.Warnings.Select(w => $"{detail}: {w}"));
            if (file.Policy is { } bundlePolicy)
            {
                LeaveOutStoredOnlyKeys(bundlePolicy, detail, notes);
                layers.Add(new(scope, bundle.Label, bundlePolicy, Detail: detail));
            }
            counted ??= ReviewRiskTiers.CountedFiles(changedPaths, ReviewFileClassifier.Default);
            for (var i = 0; i < file.Paths.Count; i++)
            {
                var entry = file.Paths[i];
                if (!entry.Applies(changedPaths, counted))
                    continue;
                var entryDetail = entry.Detail($"{detail} policyPaths[{i}]");
                LeaveOutStoredOnlyKeys(entry.Policy, entryDetail, notes);
                layers.Add(new(scope, $"{bundle.Label}:policyPaths[{i}]", entry.Policy, Detail: entryDetail) { Label = entry.Label });
            }

            for (var i = 0; i < file.RiskTiers.Count; i++)
                declarations?.Add(ReviewRiskTierDeclaration.Of(file.RiskTiers[i], scope, $"{detail} riskTiers[{i}]"));
        }

        if (bundle.Layer().Guards.Policy is { Count: > 0 } guards)
            layers.Add(new(scope, $"{bundle.Label}:guards", new JsonObject(), Detail: $"{bundle.Label} guards") { Guards = guards });
        return layers;
    }

    /// <summary>
    /// CARD-2542 (GitHub #302): the policy keys only the signed-in viewer's chips and sections (GitHub #280, #281) and the chasers (GitHub #284)
    /// read, from the instance settings and the stored org and team layers (GitHub #160) alone; no run reads them.
    /// </summary>
    public static readonly IReadOnlyList<string> StoredOnlyKeys = ["queueFilters", "queueSections", "chasers"];

    /// <summary>
    /// CARD-2542: a bundle layer's <see cref="StoredOnlyKeys"/> (any case) are taken out of <paramref name="policy"/>, each with a warning, so
    /// the merged policy does not show a key from a bundle that changes nothing.
    /// </summary>
    private static void LeaveOutStoredOnlyKeys(JsonObject policy, string detail, List<string> notes)
    {
        foreach (var key in policy.Select(p => p.Key).Where(k => StoredOnlyKeys.Contains(k, StringComparer.OrdinalIgnoreCase)).ToList())
        {
            policy.Remove(key);
            notes.Add($"{detail}: {key} is read only from the stored org and team layers (PUT /api/review-policy/layers), not from a bundle; it was left out.");
        }
    }

    /// <summary>
    /// GitHub #196: the run's risk tier from the merged <c>riskTiers</c> (declarations at the instance, a repo entry, org, team or graph
    /// layer, each with the layer that set it), the repo file's and the bundles' declarations, the PR labels and the path facts. When the
    /// tier carries a policy block it is resolved again with that block as a layer at <paramref name="tierIndex"/>. With nothing declared
    /// the resolution is returned unchanged.
    /// </summary>
    private ReviewResolvedPolicy WithRiskTier(ReviewResolvedPolicy resolved, Context context, List<ReviewPolicyLayerInput> layers, int tierIndex,
        IReadOnlyList<ReviewRiskTierDeclaration> declarations, IReadOnlyList<string> counted, List<string> notes)
    {
        ReviewPolicySettings merged;
        try
        {
            merged = ReviewPolicyLayering.ToSettings(resolved.Policy);
        }
        catch (System.Text.Json.JsonException)
        {
            return resolved;
        }

        var settings = merged.RiskTiers;
        var all = new List<ReviewRiskTierDeclaration>();
        if (settings?.Paths is { Count: > 0 } layered)
        {
            var set = resolved.Values.FirstOrDefault(v => v.Path == "riskTiers.paths");
            var source = set?.Source ?? ReviewPolicyLayering.InstanceLayer;
            var where = set?.Detail ?? (source == ReviewPolicyLayering.InstanceLayer ? ReviewPolicySettings.SectionName : source);
            for (var i = 0; i < layered.Count; i++)
                all.Add(ReviewRiskTierDeclaration.Of(layered[i], source, $"{where} riskTiers.paths[{i}]"));
        }

        all.AddRange(declarations);
        var outcome = ReviewRiskTiers.Decide(new ReviewRiskTiers.Input(settings, all, counted, context.Labels, merged.Facts,
            tier => FromInstance($"riskTiers.tiers[name={tier}]"), FromInstance("riskTiers.defaultTier")), notes);
        if (outcome is null)
            return resolved;
        if (outcome.Policy is { Count: > 0 } tierPolicy)
        {
            layers.Insert(tierIndex, new ReviewPolicyLayerInput(ReviewPolicyLayering.RiskTierLayer, $"riskTier:{outcome.Tier}", tierPolicy,
                Detail: $"risk tier '{outcome.Tier}'") { Label = outcome.Label, Guarded = outcome.Guarded });
            resolved = ReviewPolicyLayering.Resolve(policy.Value, context.Repo, layers);
            outcome = ReviewRiskTiers.Settle(outcome, resolved);
        }

        return resolved with { RiskTier = outcome };

        bool FromInstance(string prefix) => resolved.Values.Where(v => v.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .All(v => v.Source is ReviewPolicyLayering.DefaultLayer or ReviewPolicyLayering.InstanceLayer);
    }

    private async Task<string?> LayerTeamAsync(Context context, CancellationToken ct)
    {
        if (triggers is null)
            return null;
        try
        {
            var snapshot = await triggers.GetAsync(ct);
            var layer = await triggers.LayerTeamAsync(snapshot, new ReviewPollingRepo { Host = context.Host, Repo = context.Repo },
                context.RepositoryKey ?? "", ct);
            return layer.Team is { } team ? ReviewTriggerSnapshot.NormalizeTeam(team) : null;
        }
        catch (CodeHostException ex)
        {
            logger?.LogWarning(ex, "Could not read the layer team for {Repo}; its team policy is not applied", context.Repo);
            return null;
        }
    }

    private async Task<string?> ReadRepoFileAsync(Context context, List<string> notes, CancellationToken ct)
    {
        if (context.BaseSha is not { Length: > 0 } sha)
            return null;
        try
        {
            var binding = router.Resolve(context.Host, context.Repo, context.PrNumber, context.BaseRef, context.HeadRef);
            if (!binding.Host.Capabilities.CanReadFiles)
                return null;
            binding = binding with { Target = binding.Target with { Repository = CodeHostRepositoryIdentity.Parse(context.RepositoryKey) } };
            return await binding.Host.ReadFileAsync(binding.Target, sha, ReviewTriggerRepoFile.Path, ct);
        }
        catch (CodeHostException ex)
        {
            notes.Add($"repo {ReviewTriggerRepoFile.Path}@{Short(sha)} could not be read ({ex.Message}); the repo layer was left out.");
            return null;
        }
    }

    private static string Short(string? sha) => sha is { Length: > 12 } ? sha[..12] : sha ?? "";
}
