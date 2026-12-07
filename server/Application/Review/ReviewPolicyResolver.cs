using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.FileSystemGlobbing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #160: gathers the policy layers for one run (or a preview) and resolves them with
/// <see cref="ReviewPolicyLayering"/>: the instance settings (with their <c>Review:Policy:Repos</c> entry), then the stored
/// org layer (repo owner), team layer (the given team, else the repo's layer team), graph layers (workflow name, then revision
/// id), the repo's <c>.antiphon/review/policy.yaml</c> at the base SHA (its <c>policy</c>, then each matching
/// <c>policyPaths</c> entry), and the run overrides. Everything but the instance is read per call, so a change applies to the
/// next run without a restart.
/// </summary>
public sealed class ReviewPolicyResolver(
    IOptions<ReviewPolicySettings> policy,
    CodeHostRouter router,
    IReviewPolicyStore? store = null,
    ReviewTriggerSnapshot? triggers = null,
    ILogger<ReviewPolicyResolver>? logger = null)
{
    /// <summary>What a resolution reads: the run's repo, base, changed paths, workflow, team and overrides.</summary>
    /// <param name="Team">An explicit <c>org/team</c>; null looks up the repo's layer team when any team layer is stored.</param>
    /// <param name="RepoFileContent">The repo file's text for a preview; null reads it at <paramref name="BaseSha"/>.</param>
    /// <param name="Bundles">GitHub #174: the run's layer bundles; each org, team and facet bundle's <c>policy.yaml</c> is a layer
    /// after the stored layer of the same scope (org bundle after the stored org layer, team bundle after the stored team layer,
    /// facets after the team), before the graph layers.</param>
    public sealed record Context(ReviewHost Host, string Repo, string? RepositoryKey = null, int? PrNumber = null, string? BaseRef = null,
        string? HeadRef = null, string? BaseSha = null, IReadOnlyList<string>? ChangedPaths = null, string? WorkflowName = null,
        Guid? WorkflowRevisionId = null, JsonObject? RunOverrides = null, bool MayLowerGates = false, string? Team = null,
        string? RepoFileContent = null, IReadOnlyList<Layers.ReviewBundle>? Bundles = null);

    public ReviewPolicySettings Instance => policy.Value;

    public async Task<ReviewResolvedPolicy> ResolveAsync(Context context, CancellationToken ct)
    {
        var notes = new List<string>();
        var layers = new List<ReviewPolicyLayerInput>();
        var stored = store is null ? [] : await store.ListAsync(ct);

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
            var paths = context.ChangedPaths ?? [];
            for (var i = 0; i < file.Paths.Count; i++)
            {
                var entry = file.Paths[i];
                var matcher = new Matcher(StringComparison.Ordinal);
                matcher.AddIncludePatterns(entry.Match);
                if (paths.Count > 0 && matcher.Match(paths).HasMatches)
                    layers.Add(new(ReviewPolicyLayering.RepoLayer, $"{context.Repo}:policyPaths[{i}]", entry.Policy,
                        Detail: entry.Detail($"repo policyPaths[{i}]")) { Label = entry.Label });
            }
        }

        // GitHub #179: the repo layer's own layer.yaml guards bind the run's overrides.
        if ((context.Bundles ?? []).FirstOrDefault(b => b.Kind == Layers.ReviewLayerKinds.Repo) is { } repoBundle
            && repoBundle.Layer().Guards.Policy is { Count: > 0 } repoGuards)
            layers.Add(new(ReviewPolicyLayering.RepoLayer, $"{repoBundle.Label}:guards", new JsonObject(), Detail: $"{repoBundle.Label} guards")
                { Guards = repoGuards });

        if (context.RunOverrides is { Count: > 0 } overrides)
            layers.Add(new(ReviewPolicyLayering.RunLayer, "overrides", overrides, Strict: true, MayLowerGates: context.MayLowerGates,
                Detail: "run overrides"));

        var resolved = ReviewPolicyLayering.Resolve(policy.Value, context.Repo, layers);
        return notes.Count == 0 ? resolved : resolved with { Warnings = [.. notes, .. resolved.Warnings] };

        void AddBundles(string kind, string scope)
        {
            foreach (var bundle in (context.Bundles ?? []).Where(b => b.Kind == kind))
                layers.AddRange(BundleLayers(bundle, scope, context.ChangedPaths ?? [], notes));
        }

        void AddStored(string scope, string key)
        {
            if (stored.FirstOrDefault(l => l.Scope == scope && l.Key == key) is not { } layer)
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
    /// </summary>
    public static IReadOnlyList<ReviewPolicyLayerInput> BundleLayers(Layers.ReviewBundle bundle, string scope, IReadOnlyList<string> changedPaths,
        List<string> notes)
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
                layers.Add(new(scope, bundle.Label, bundlePolicy, Detail: detail));
            for (var i = 0; i < file.Paths.Count; i++)
            {
                var entry = file.Paths[i];
                var matcher = new Matcher(StringComparison.Ordinal);
                matcher.AddIncludePatterns(entry.Match);
                if (changedPaths.Count > 0 && matcher.Match(changedPaths).HasMatches)
                    layers.Add(new(scope, $"{bundle.Label}:policyPaths[{i}]", entry.Policy,
                        Detail: entry.Detail($"{detail} policyPaths[{i}]")) { Label = entry.Label });
            }
        }

        if (bundle.Layer().Guards.Policy is { Count: > 0 } guards)
            layers.Add(new(scope, $"{bundle.Label}:guards", new JsonObject(), Detail: $"{bundle.Label} guards") { Guards = guards });
        return layers;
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
