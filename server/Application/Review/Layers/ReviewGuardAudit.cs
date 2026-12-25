using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using YamlDotNet.RepresentationModel;

namespace Antiphon.Server.Application.Review.Layers;

/// <summary>
/// GitHub #179: checks a change to review configuration against the guards before it is merged. A pull request's own run reads its
/// repo's <c>.antiphon/review</c> at the base SHA (a PR cannot weaken its own review), so the run looks at the head as well: each
/// change there a guard would refuse once merged is flagged on the run, with the guard and the layer that set it. The same holds for
/// a pull request to a configured bundle's folder (the org, a team or a facet): it is checked against the guards of the layers above it.
/// </summary>
public static class ReviewGuardAudit
{
    /// <summary>The pull request: where it lives, its base and head, and its changed paths.</summary>
    public sealed record Context(ReviewHost Host, string Repo, string? RepositoryKey, int? PrNumber, string? BaseRef, string? HeadRef, string? BaseSha,
        string? HeadSha, IReadOnlyList<string> ChangedPaths);

    /// <summary>
    /// The guard decisions (<see cref="ReviewGuardDecision.Flagged"/>) for the review configuration a pull request changes: its repo's
    /// <c>.antiphon/review</c> (under every guard of the instance and the run's layers) and any configured bundle folder of this repo
    /// (under the guards of the layers above that bundle). Empty when it changes none, or the host cannot read files.
    /// </summary>
    public static async Task<IReadOnlyList<ReviewGuardDecision>> PullRequestAsync(CodeHostRouter router, ReviewLayerSettings? layers, ReviewGuardSet guards,
        IReadOnlyList<ReviewBundle> bundles, ReviewPolicyResolver? policy, Context context, ReviewAgentSettings agents, CancellationToken ct)
    {
        if (context.HeadSha is not { Length: > 0 } head || context.ChangedPaths.Count == 0)
            return [];
        var decisions = new List<ReviewGuardDecision>();
        try
        {
            var binding = router.Resolve(context.Host, context.Repo, context.PrNumber, context.BaseRef, context.HeadRef);
            if (!binding.Host.Capabilities.CanReadFiles)
                return [];
            binding = binding with { Target = binding.Target with { Repository = CodeHostRepositoryIdentity.Parse(context.RepositoryKey) } };

            // The repo layer: .antiphon/review at the head.
            var prefix = ReviewBundleLayout.RepoRoot + "/";
            var changed = context.ChangedPaths.Where(p => p.StartsWith(prefix, StringComparison.Ordinal)).ToList();
            if (changed.Count > 0)
            {
                var files = new SortedDictionary<string, string>(
                    (await ReviewBundleReader.ReadRepoAsync(binding.Host, binding.Target, head, ct)).ToDictionary(), StringComparer.Ordinal);
                foreach (var path in changed.Where(p => p.StartsWith(ReviewCheckCatalogue.RepoChecksDirectory + "/", StringComparison.Ordinal)
                             && p.EndsWith(".md", StringComparison.OrdinalIgnoreCase)))
                {
                    if (await ReadAsync(binding, head, path, ct) is { } text)
                        files[path[prefix.Length..]] = text;
                }

                var label = $"repo@{ReviewBundle.Short(head)} (this pull request)";
                var bundle = new ReviewBundle(ReviewLayerKinds.Repo, context.Repo, context.Host, context.Repo, ReviewBundleLayout.RepoRoot, head, true, null,
                    files, []);
                decisions.AddRange(Audit(bundle, label, guards.RepoIndex, guards, agents, bundles.Take(guards.RepoIndex).ToList()));
                decisions.AddRange(RemovedGuards(bundles.FirstOrDefault(b => b.Kind == ReviewLayerKinds.Repo), bundle, label));
                if (policy is not null && changed.Contains(ReviewTriggerRepoFile.Path, StringComparer.Ordinal)
                    && await ReadAsync(binding, head, ReviewTriggerRepoFile.Path, ct) is { } policyText)
                {
                    var resolved = await policy.ResolveAsync(new ReviewPolicyResolver.Context(context.Host, context.Repo, context.RepositoryKey, context.PrNumber,
                        context.BaseRef, context.HeadRef, context.BaseSha, context.ChangedPaths, RepoFileContent: policyText,
                        Bundles: bundles.Count == 0 ? null : bundles), ct);
                    decisions.AddRange((resolved.Guards ?? []).Where(g => g.Layer.StartsWith(ReviewPolicyLayering.RepoLayer, StringComparison.Ordinal))
                        .Select(g => Flag(g, label)));
                }
            }

            // A configured bundle's folder in this repo.
            decisions.AddRange(await BundleFoldersAsync(binding, layers, bundles, policy, context, head, agents, ct));
        }
        catch (CodeHostException)
        {
            // The audit is advisory: a host that cannot be read leaves the run as it is.
        }

        return decisions;
    }

    /// <summary>
    /// The guard decisions a bundle's files would meet as a layer at <paramref name="index"/>: a locked check disabled, weakened or
    /// replaced, an overlay operation on a locked node, a replace or remove of a locked anchor, a category routed below its minimum tier.
    /// Pure: the decisions are <see cref="ReviewGuardDecision.Flagged"/> (a change to a lower field of a locked check is flagged whatever
    /// its direction; the run refuses only a lowering).
    /// </summary>
    public static IReadOnlyList<ReviewGuardDecision> Audit(ReviewBundle bundle, string label, int index, ReviewGuardSet guards,
        ReviewAgentSettings? agents = null, IReadOnlyList<ReviewBundle>? inherited = null)
    {
        var decisions = new List<ReviewGuardDecision>();
        var problems = new List<string>();

        // Checks: a patch that disables or weakens a locked check, and a check file with a locked id (a replacement).
        if (ReviewChecksPatch.Parse(bundle.File(ReviewBundleLayout.ChecksPatchFile), label, problems) is { } patch)
        {
            foreach (var id in patch.Disable)
            {
                if (guards.LockedCheck(id, index) is { } rule)
                    decisions.Add(Flagged(rule, label, id, "disable", $"{ReviewBundleLayout.ChecksPatchFile} disables locked check {id}"));
            }

            foreach (var (id, fields) in patch.Change)
            {
                if (guards.LockedCheck(id, index) is { } rule && (fields.Severity is not null || fields.Status is not null || fields.Triggers is not null))
                    decisions.Add(Flagged(rule, label, id, "change", $"{ReviewBundleLayout.ChecksPatchFile} changes the severity, status or triggers of locked check {id}"));
                if (fields.RequiresHuman == false && guards.HumanRaiseOnly(id, index) is { } human)
                    decisions.Add(Flagged(human, label, id, "requiresHuman false", $"{ReviewBundleLayout.ChecksPatchFile} turns requiresHuman off for {id}"));
            }
        }

        foreach (var (relative, text) in bundle.CheckFiles)
        {
            if (ReviewCheckParser.Parse(text, relative).Check is { } check && guards.LockedCheck(check.Id, index) is { } rule)
                decisions.Add(Flagged(rule, label, check.Id, "replace", $"checks/{relative} replaces locked check {check.Id}"));
        }

        // Workflow: an overlay operation on a locked node.
        if (bundle.File(ReviewBundleLayout.WorkflowFile) is { } workflow)
        {
            foreach (var (node, op) in OverlayTargets(workflow))
            {
                if (guards.LockedNode(node, index) is { } rule)
                    decisions.Add(Flagged(rule, label, node, op, $"{ReviewBundleLayout.WorkflowFile} {op} locked node {node}"));
            }
        }

        // Prompts: a replace or remove of a locked anchor.
        var locks = new ReviewPromptPatchSet([], [.. ReviewPromptPatchSet.BuiltInLocks, .. guards.AnchorLocks],
            new Dictionary<string, IReadOnlyDictionary<string, string>>()) { Guards = guards };
        foreach (var (relative, text) in bundle.PatchFiles)
        {
            var parsed = ReviewPromptPatchFile.Parse(text, label, index, relative);
            foreach (var op in parsed.Ops.Where(o => o.Op is "replace" or "remove"))
            {
                if (locks.LockOf(parsed.Target, op.Anchor, index) is { } anchorLock)
                    decisions.Add(new ReviewGuardDecision(ReviewGuardKinds.Prompts, anchorLock.Guard ?? $"{ReviewGuardRules.LockAnchors} {op.Anchor}",
                        anchorLock.Layer, label, $"{parsed.Target}#{op.Anchor}", $"{op.Op} ({relative})", ReviewGuardDecision.Flagged)
                    {
                        Message = $"{label}: {relative} would {op.Op} anchor '{op.Anchor}' of {parsed.Target}, which is locked by {anchorLock.Layer}; "
                            + "once merged, the guard refuses it (an append is accepted).",
                    });
            }
        }

        // Models: a category route below its minimum tier.
        if (bundle.File(ReviewBundleLayout.ModelsFile) is not null && guards.Any(ReviewGuardKinds.Models))
        {
            agents ??= new ReviewAgentSettings();
            var order = agents.EffectiveTiers;
            var models = ReviewBundleModels.Resolve(null, [.. inherited ?? [], bundle], agents);
            foreach (var rule in guards.Rules.Where(r => r.Rule == ReviewGuardRules.MinModelTier && r.Scope == "categories" && r.LayerIndex < index))
            {
                if (models.Origins.GetValueOrDefault(("categories", rule.Target.ToLowerInvariant())) != bundle.Label
                    || models.Settings?.Categories.GetValueOrDefault(rule.Target) is not { } route)
                    continue;
                var (kind, name) = !string.IsNullOrWhiteSpace(route.Tier) ? (ReviewModelChoice.TierKind, route.Tier)
                    : !string.IsNullOrWhiteSpace(route.Chain) ? (ReviewModelChoice.ChainKind, route.Chain) : (ReviewModelChoice.ProfileKind, route.Profile);
                var minimum = models.CanonicalTier(rule.Tier, rule.LayerIndex);
                if (ReviewModelTiers.Rank(kind, name, order) < ReviewModelTiers.Rank(minimum, order))
                    decisions.Add(Flagged(rule, label, rule.Target, $"route {name}",
                        $"{ReviewBundleLayout.ModelsFile} routes {rule.Target} to {name}, below the minimum tier {minimum}"));
            }
        }

        return decisions;
    }

    /// <summary>Each guard <paramref name="before"/>'s <c>layer.yaml</c> declares that <paramref name="after"/>'s no longer does: a loosening, flagged.</summary>
    public static IReadOnlyList<ReviewGuardDecision> RemovedGuards(ReviewBundle? before, ReviewBundle after, string label)
    {
        if (before?.File(ReviewBundleLayout.LayerFile) is null)
            return [];
        var was = ReviewGuardSet.From(null, [before]).Rules.Where(r => r.Layer == before.Label).ToList();
        var now = ReviewGuardSet.From(null, [after]).Rules.Where(r => r.Layer == after.Label).Select(r => r.Describe()).ToHashSet(StringComparer.Ordinal);
        return was.Where(r => !now.Contains(r.Describe())).Select(r => new ReviewGuardDecision(r.Kind, r.Describe(), before.Label, label, r.Target,
            "remove guard", ReviewGuardDecision.Flagged)
        {
            Message = $"{label}: {ReviewBundleLayout.LayerFile} removes the guard {r.Describe()}; the layers below would no longer be held to it.",
        }).ToList();
    }

    /// <summary>The nodes an overlay operates on and how (<c>remove</c>, <c>skip</c>, <c>replace</c>, <c>override</c>, <c>set node.field</c>, <c>removeEdges</c>).</summary>
    public static IReadOnlyList<(string Node, string Op)> OverlayTargets(string overlayYaml)
    {
        var targets = new List<(string, string)>();
        try
        {
            if (SafeYaml.Load(overlayYaml).Documents is not [{ RootNode: YamlMappingNode root }, ..])
                return [];
            foreach (var op in new[] { "remove", "skip" })
            {
                if (ReviewBundleYaml.Child(root, op) is YamlSequenceNode list)
                    targets.AddRange(list.Children.OfType<YamlScalarNode>().Select(s => ((s.Value ?? "").Trim(), op)));
            }

            foreach (var op in new[] { "replace", "override", "set" })
            {
                if (ReviewBundleYaml.Child(root, op) is not YamlMappingNode map)
                    continue;
                foreach (var key in map.Children.Keys.OfType<YamlScalarNode>().Select(k => (k.Value ?? "").Trim()))
                    targets.Add(op == "set" ? (key.Split('.')[0], $"set {key}") : (key, op));
            }

            if (ReviewBundleYaml.Child(root, "removeEdges") is YamlSequenceNode edges)
            {
                foreach (var edge in edges.Children.OfType<YamlScalarNode>().Select(s => s.Value ?? ""))
                {
                    var parts = Regex.Split(edge, "->").Select(p => Regex.Replace(p, @"\[.*\]", "").Trim()).Where(p => p.Length > 0).ToList();
                    targets.AddRange(parts.Select(p => (p, $"removeEdges {edge.Trim()}")));
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return [];
        }

        return targets.Where(t => t.Item1.Length > 0).ToList();
    }

    private static async Task<IReadOnlyList<ReviewGuardDecision>> BundleFoldersAsync(CodeHostBinding binding, ReviewLayerSettings? layers,
        IReadOnlyList<ReviewBundle> bundles, ReviewPolicyResolver? policy, Context context, string head, ReviewAgentSettings agents, CancellationToken ct)
    {
        if (layers is null)
            return [];
        var decisions = new List<ReviewGuardDecision>();
        var org = bundles.Where(b => b.Kind == ReviewLayerKinds.Org).ToList();
        var sources = new List<(string Kind, ReviewBundleSourceSettings Source, string Placeholder)>();
        if (layers.Org is { } orgSource)
            sources.Add((ReviewLayerKinds.Org, orgSource, ""));
        foreach (var (_, team) in layers.Teams)
            sources.Add((ReviewLayerKinds.Team, team, "{team}"));
        if (layers.Facets is { } facets)
            sources.Add((ReviewLayerKinds.Facet, facets, "{facet}"));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (kind, source, placeholder) in sources.Where(s => string.Equals(s.Source.Repo?.Trim(), context.Repo, StringComparison.OrdinalIgnoreCase)))
        {
            foreach (var folder in Folders(ReviewBundleLayout.Root(source.Path), context.ChangedPaths))
            {
                if (!seen.Add(folder))
                    continue;
                // The guards of the layers above this one: the instance's for the org; the instance's and the org's for a team or facet.
                var above = kind == ReviewLayerKinds.Org ? [] : org;
                var guards = ReviewGuardSet.From(layers, above, policy?.Instance.Guards);
                var problems = new List<string>();
                var (files, _) = await ReviewBundleReader.ReadAsync(binding.Host, binding.Target, head, folder, $"{kind} {folder}", problems, ct);
                var name = placeholder.Length == 0 ? kind : folder;
                var bundle = new ReviewBundle(kind, name, context.Host, context.Repo, folder, head, true, null, files, []);
                var label = $"{kind} {folder}@{ReviewBundle.Short(head)} (this pull request)";
                decisions.AddRange(Audit(bundle, label, above.Count, guards, agents, above));
                if (context.BaseSha is { Length: > 0 } baseSha)
                {
                    var (baseFiles, _) = await ReviewBundleReader.ReadAsync(binding.Host, binding.Target, baseSha, folder, $"{kind} {folder}", problems, ct);
                    decisions.AddRange(RemovedGuards(new ReviewBundle(kind, name, context.Host, context.Repo, folder, baseSha, true, null, baseFiles, []), bundle, label));
                }

                if (policy is not null && bundle.File(ReviewBundleLayout.PolicyFile) is not null)
                {
                    var inputs = above.SelectMany(b => ReviewPolicyResolver.BundleLayers(b, ReviewPolicyLayering.OrgLayer, context.ChangedPaths, problems))
                        .Concat(ReviewPolicyResolver.BundleLayers(bundle, kind == ReviewLayerKinds.Org ? ReviewPolicyLayering.OrgLayer : kind, [], problems)).ToList();
                    var resolved = ReviewPolicyLayering.Resolve(policy.Instance, null, inputs);
                    decisions.AddRange((resolved.Guards ?? []).Where(g => g.Layer.StartsWith(bundle.Label, StringComparison.Ordinal)).Select(g => Flag(g, label)));
                }
            }
        }

        return decisions;
    }

    /// <summary>The bundle folders a template (<c>teams/{team}</c>, <c>company</c>) names that hold a changed bundle file.</summary>
    internal static IReadOnlyList<string> Folders(string template, IReadOnlyList<string> changed)
    {
        var pattern = template.Length == 0 ? "^"
            : "^" + Regex.Escape(template).Replace(@"\{team}", "[^/]+").Replace(@"\{org}", "[^/]+").Replace(@"\{facet}", "[^/]+") + "/";
        var regex = new Regex(pattern, RegexOptions.CultureInvariant);
        var folders = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var path in changed)
        {
            var match = regex.Match(path);
            if (!match.Success)
                continue;
            var relative = path[match.Length..];
            if (ReviewBundleLayout.InLayout(relative))
                folders.Add(match.Value.TrimEnd('/'));
        }

        return folders.ToList();
    }

    private static ReviewGuardDecision Flagged(ReviewGuardRule rule, string label, string target, string change, string what) =>
        ReviewGuardDecision.Of(rule, label, target, change, ReviewGuardDecision.Flagged,
            $"{label}: {what}, which is locked by {rule.Layer} ({rule.Describe()}); once merged, the guard refuses it and runs keep the guarded value.");

    private static ReviewGuardDecision Flag(ReviewGuardDecision refused, string label) => refused with
    {
        Layer = label,
        Outcome = ReviewGuardDecision.Flagged,
        Message = $"{label}: {refused.Message} Once merged, the guard refuses it.",
    };

    private static async Task<string?> ReadAsync(CodeHostBinding binding, string sha, string path, CancellationToken ct)
    {
        try
        {
            return await binding.Host.ReadFileAsync(binding.Target, sha, path, ct);
        }
        catch (CodeHostException ex) when (ex.Kind is CodeHostFailureKind.NotFound or CodeHostFailureKind.Unsupported or CodeHostFailureKind.TooLarge)
        {
            return null;
        }
    }
}
