using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Settings;
using YamlDotNet.RepresentationModel;

namespace Antiphon.Server.Application.Review.Layers;

/// <summary>GitHub #179: the kinds of configuration a guard can hold a lower layer to.</summary>
public static class ReviewGuardKinds
{
    public const string Checks = "checks";
    public const string Workflow = "workflow";
    public const string Models = "models";
    public const string Prompts = "prompts";
    public const string Policy = "policy";

    public static readonly IReadOnlyList<string> All = [Checks, Workflow, Models, Prompts, Policy];
}

/// <summary>GitHub #179: the guard rules a layer can declare (<c>layer.yaml</c> <c>guards:</c> keys).</summary>
public static class ReviewGuardRules
{
    public const string LockChecks = "lockChecks";
    public const string RequiresHumanRaiseOnly = "requiresHumanRaiseOnly";
    public const string LockNodes = "lockNodes";
    public const string MinModelTier = "minModelTier";
    public const string LockAnchors = "lockAnchors";
    public const string Policy = "policy";

    public static readonly IReadOnlyList<string> Keys = [LockChecks, RequiresHumanRaiseOnly, LockNodes, MinModelTier, LockAnchors, Policy];
}

/// <summary>
/// GitHub #179: one guard in force: its kind, its rule (<see cref="ReviewGuardRules"/>), what it holds (a check id glob, a node id, an
/// anchor, a category, a policy path), the layer that set it and that layer's place in the stack (<see cref="LayerIndex"/>: the guard
/// binds every layer after it). <see cref="Tier"/> and <see cref="Scope"/> are a minimum model tier's; <see cref="Bounds"/> a policy guard's.
/// </summary>
public sealed record ReviewGuardRule(string Kind, string Rule, string Target, string Layer, int LayerIndex)
{
    public string? Tier { get; init; }
    public string? Scope { get; init; }
    public string? Bounds { get; init; }

    /// <summary>The guard in words (<see cref="Describe"/>), for the effective configuration view.</summary>
    public string Description => Describe();

    /// <summary><c>lockChecks SEC-*</c>, <c>minModelTier categories.security &gt;= deep</c>, <c>policy approval.blockMinConfidence (max 0.8)</c>.</summary>
    public string Describe() => Rule switch
    {
        ReviewGuardRules.MinModelTier => $"{Rule} {Scope}.{Target} >= {Tier}",
        ReviewGuardRules.Policy => $"{Rule} {Target}" + (Bounds is { Length: > 0 } bounds ? $" ({bounds})" : ""),
        _ => $"{Rule} {Target}",
    };
}

/// <summary>
/// GitHub #179: what one guard did to one change: <see cref="Outcome"/> <c>refused</c> (the change was rejected and the run uses the
/// guarded value; the layer's other changes still apply), <c>raised</c> (a model route below the minimum tier was raised to it), or
/// <c>flagged</c> (a pull request's own review configuration change would be refused once merged). It names the guard, the layer that
/// set it (<see cref="GuardLayer"/>) and the layer that tried (<see cref="Layer"/>).
/// </summary>
public sealed record ReviewGuardDecision(string Kind, string Guard, string GuardLayer, string Layer, string Target, string Change, string Outcome)
{
    public const string Refused = "refused";
    public const string Raised = "raised";
    public const string Flagged = "flagged";

    public string? Message { get; init; }

    [JsonIgnore]
    public string Key => $"{Kind}|{Layer}|{Target}|{Change}|{Outcome}";

    public string Describe() => Message ?? $"{Layer}: {Change} {Target} {Outcome} by {GuardLayer} ({Guard})";

    public static ReviewGuardDecision Of(ReviewGuardRule rule, string layer, string target, string change, string outcome, string message) =>
        new(rule.Kind, rule.Describe(), rule.Layer, layer, target, change, outcome) { Message = message };
}

/// <summary>
/// GitHub #179: the guards one layer declares: in a bundle's <c>layer.yaml</c> under <c>guards:</c> (and for the instance in
/// <c>Review:Layers:Guards</c>, <c>Review:Layers:LockAnchors</c> and <c>Review:Policy:Guards</c>).
/// <code>
/// guards:
///   lockChecks: [ "SEC-*" ]                 # not disabled, replaced, lowered in severity or status, retriggered; sections append-only
///   requiresHumanRaiseOnly: [ "*" ]          # requiresHuman may go to true, never back to false
///   lockNodes: [ verify, human-gate ]        # an overlay may not remove, skip, replace, override or set them
///   minModelTier: { categories: { security: deep }, checks: { "SEC-*": deep }, paths: { "security/**": deep } }
///   lockAnchors: [ do-not-flag, "reviewer-brief#answer-format" ]
///   policy: [ { path: approval.blockMinConfidence, max: 0.8 }, { path: humanRequiredCategories, raiseOnly: true } ]
/// </code>
/// <c>minModelTier: { security: deep }</c> (keys other than categories, checks and paths) is read as categories.
/// </summary>
public sealed record ReviewLayerGuards
{
    public static readonly ReviewLayerGuards Empty = new();

    public IReadOnlyList<string> LockChecks { get; init; } = [];
    public IReadOnlyList<string> RequiresHumanRaiseOnly { get; init; } = [];
    public IReadOnlyList<string> LockNodes { get; init; } = [];
    public IReadOnlyDictionary<string, string> MinTierCategories { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyDictionary<string, string> MinTierChecks { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyDictionary<string, string> MinTierPaths { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
    public IReadOnlyList<string> LockAnchors { get; init; } = [];
    public IReadOnlyList<ReviewPolicyGuard> Policy { get; init; } = [];

    public bool IsEmpty => LockChecks.Count == 0 && RequiresHumanRaiseOnly.Count == 0 && LockNodes.Count == 0 && MinTierCategories.Count == 0
        && MinTierChecks.Count == 0 && MinTierPaths.Count == 0 && LockAnchors.Count == 0 && Policy.Count == 0;

    /// <summary>The instance's guards.</summary>
    public static ReviewLayerGuards From(ReviewLayerSettings? layers, IReadOnlyList<ReviewPolicyGuard>? policy = null)
    {
        var guards = layers?.Guards ?? new ReviewLayerGuardSettings();
        return new ReviewLayerGuards
        {
            LockChecks = Clean(guards.LockChecks),
            RequiresHumanRaiseOnly = Clean(guards.RequiresHumanRaiseOnly),
            LockNodes = Clean(guards.LockNodes),
            MinTierCategories = Tiers(guards.MinModelTier.Categories, StringComparer.OrdinalIgnoreCase),
            MinTierChecks = Tiers(guards.MinModelTier.Checks, StringComparer.OrdinalIgnoreCase),
            MinTierPaths = Tiers(guards.MinModelTier.Paths, StringComparer.Ordinal),
            LockAnchors = Clean(layers?.LockAnchors ?? []),
            Policy = policy ?? [],
        };

        static IReadOnlyList<string> Clean(IEnumerable<string> values) => values.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()).ToList();

        static IReadOnlyDictionary<string, string> Tiers(Dictionary<string, string> map, StringComparer comparer) =>
            map.Where(m => !string.IsNullOrWhiteSpace(m.Key) && !string.IsNullOrWhiteSpace(m.Value))
                .ToDictionary(m => m.Key.Trim(), m => m.Value.Trim().ToLowerInvariant(), comparer);
    }

    /// <summary>A <c>layer.yaml</c> <c>guards:</c> mapping; each entry that does not read is added to <paramref name="problems"/> and left out.</summary>
    public static ReviewLayerGuards Parse(YamlNode? node, string label, List<string>? problems)
    {
        if (node is null)
            return Empty;
        var where = $"{label}: {ReviewBundleLayout.LayerFile} guards";
        if (node is not YamlMappingNode root)
        {
            problems?.Add($"{where} must be a mapping of {string.Join(", ", ReviewGuardRules.Keys)}; no guard was read.");
            return Empty;
        }

        foreach (var unknown in root.Children.Keys.OfType<YamlScalarNode>().Select(k => k.Value ?? "").Where(k => !ReviewGuardRules.Keys.Contains(k)))
            problems?.Add($"{where}: unknown guard '{unknown}'; use {string.Join(", ", ReviewGuardRules.Keys)}.");
        var categories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var checks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        if (ReviewBundleYaml.Child(root, ReviewGuardRules.MinModelTier) is { } tiers)
        {
            if (tiers is YamlMappingNode tierMap)
            {
                foreach (var (key, value) in tierMap.Children)
                {
                    var name = (key as YamlScalarNode)?.Value?.Trim() ?? "";
                    if (name is "categories" or "checks" or "paths")
                    {
                        if (value is YamlMappingNode scoped)
                            Read(scoped, name == "categories" ? categories : name == "checks" ? checks : paths, $"{where}.minModelTier.{name}");
                        else
                            problems?.Add($"{where}.minModelTier.{name} must map keys to a tier name.");
                    }
                    else if (value is YamlScalarNode { Value: { Length: > 0 } tier } && name.Length > 0)
                        categories[name] = tier.Trim().ToLowerInvariant();
                    else
                        problems?.Add($"{where}.minModelTier.{name} must be a tier name.");
                }
            }
            else
            {
                problems?.Add($"{where}.minModelTier must be a mapping (categories, checks, paths).");
            }
        }

        return new ReviewLayerGuards
        {
            LockChecks = ReviewBundleYaml.List(root, ReviewGuardRules.LockChecks),
            RequiresHumanRaiseOnly = ReviewBundleYaml.List(root, ReviewGuardRules.RequiresHumanRaiseOnly),
            LockNodes = ReviewBundleYaml.List(root, ReviewGuardRules.LockNodes),
            MinTierCategories = categories,
            MinTierChecks = checks,
            MinTierPaths = paths,
            LockAnchors = ReviewBundleYaml.List(root, ReviewGuardRules.LockAnchors),
            Policy = PolicyGuards(ReviewBundleYaml.Child(root, ReviewGuardRules.Policy), where, problems),
        };

        void Read(YamlMappingNode map, Dictionary<string, string> into, string at)
        {
            foreach (var (key, value) in map.Children)
            {
                if (key is YamlScalarNode { Value: { Length: > 0 } name } && value is YamlScalarNode { Value: { Length: > 0 } tier })
                    into[name.Trim()] = tier.Trim().ToLowerInvariant();
                else
                    problems?.Add($"{at}: each entry maps a key to a tier name.");
            }
        }
    }

    private static IReadOnlyList<ReviewPolicyGuard> PolicyGuards(YamlNode? node, string where, List<string>? problems)
    {
        if (node is null)
            return [];
        if (node is not YamlSequenceNode list)
        {
            problems?.Add($"{where}.policy must be a list of {{ path, locked, min, max, raiseOnly, lowerOnly }}.");
            return [];
        }

        var guards = new List<ReviewPolicyGuard>();
        for (var i = 0; i < list.Children.Count; i++)
        {
            if (list.Children[i] is not YamlMappingNode row || ReviewBundleYaml.Scalar(row, "path") is not { Length: > 0 } path)
            {
                problems?.Add($"{where}.policy[{i}] needs a path; it guards nothing.");
                continue;
            }

            var guard = new ReviewPolicyGuard
            {
                Path = path,
                Locked = Flag(row, "locked"),
                RaiseOnly = Flag(row, "raiseOnly"),
                LowerOnly = Flag(row, "lowerOnly"),
                Min = Number(row, "min"),
                Max = Number(row, "max"),
                // GitHub #196: a severity bound, as min/max: major or minSeverity/maxSeverity.
                MinSeverity = Severity(row, "minSeverity") ?? Severity(row, "min"),
                MaxSeverity = Severity(row, "maxSeverity") ?? Severity(row, "max"),
            };
            if (!guard.Locked && !guard.RaiseOnly && !guard.LowerOnly && guard.Min is null && guard.Max is null
                && guard.MinSeverity is null && guard.MaxSeverity is null)
                problems?.Add($"{where}.policy[{i}] ({path}) sets no bound; set locked, min, max, raiseOnly or lowerOnly.");
            else if (guard.RaiseOnly && guard.LowerOnly)
                problems?.Add($"{where}.policy[{i}] ({path}) cannot be both raiseOnly and lowerOnly.");
            else
                guards.Add(guard);
        }

        return guards;

        static bool Flag(YamlMappingNode row, string key) => bool.TryParse(ReviewBundleYaml.Scalar(row, key), out var value) && value;

        static double? Number(YamlMappingNode row, string key) =>
            double.TryParse(ReviewBundleYaml.Scalar(row, key), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;

        static string? Severity(YamlMappingNode row, string key) =>
            ReviewBundleYaml.Scalar(row, key) is { } text && ReviewRiskTiers.Severities.Contains(text.Trim()) ? text.Trim() : null;
    }
}

/// <summary>
/// GitHub #179: every guard in force for one run (or preview), in one mechanism for every kind and every layer: the built-in brief
/// anchors, the instance's guards (<c>Review:Layers:Guards</c>, <c>Review:Layers:LockAnchors</c>, <c>Review:Policy:Guards</c>), and each
/// layer bundle's <c>layer.yaml</c> <c>guards:</c> in layer order. A guard binds the layers after the one that set it, so a lower layer
/// can only add guards (tighten), never drop a parent's. Layer indexes: the built-in brief -2, the instance -1, each bundle its place in
/// the run's bundle list (org, team, facets, repo), the repo layer the repo bundle's place (else after every bundle), and a run's own
/// overrides <see cref="RunIndex"/>.
/// </summary>
public sealed class ReviewGuardSet
{
    public const int BuiltInIndex = -2;
    public const int InstanceIndex = -1;
    public const int RunIndex = int.MaxValue;
    public const string InstanceLayer = "instance";
    public const string RunLayer = "run";

    public static readonly ReviewGuardSet Empty = new([], [], new Dictionary<string, int>(StringComparer.Ordinal), 0);

    private readonly IReadOnlyDictionary<string, int> _indexes;

    private ReviewGuardSet(IReadOnlyList<ReviewGuardRule> rules, IReadOnlyList<string> problems, IReadOnlyDictionary<string, int> indexes, int repoIndex)
    {
        Rules = rules;
        Problems = problems;
        _indexes = indexes;
        RepoIndex = repoIndex;
    }

    public IReadOnlyList<ReviewGuardRule> Rules { get; }

    /// <summary>Guard entries that do not read: reported, never ignored.</summary>
    public IReadOnlyList<string> Problems { get; }

    /// <summary>The repo layer's index: the repo bundle's place, else after every bundle.</summary>
    public int RepoIndex { get; }

    public bool IsEmpty => Rules.Count == 0;

    public bool Any(string kind) => Rules.Any(r => r.Kind == kind);

    /// <summary>The guards of <paramref name="bundles"/> (in the run's layer order) under the instance's.</summary>
    public static ReviewGuardSet From(ReviewLayerSettings? layers, IReadOnlyList<ReviewBundle>? bundles, IReadOnlyList<ReviewPolicyGuard>? instancePolicy = null)
    {
        var rules = new List<ReviewGuardRule>();
        var problems = new List<string>();
        var indexes = new Dictionary<string, int>(StringComparer.Ordinal);
        Add(ReviewLayerGuards.From(layers, instancePolicy), InstanceLayer, InstanceIndex);
        var list = bundles ?? [];
        for (var i = 0; i < list.Count; i++)
        {
            indexes.TryAdd(list[i].Label, i);
            var file = list[i].Layer(problems);
            Add(file.Guards, list[i].Label, i);
        }

        var repo = list.ToList().FindIndex(b => b.Kind == ReviewLayerKinds.Repo);
        return rules.Count == 0 && problems.Count == 0 && indexes.Count == 0 ? Empty
            : new ReviewGuardSet(rules, problems, indexes, repo < 0 ? list.Count : repo);

        void Add(ReviewLayerGuards guards, string layer, int index)
        {
            rules.AddRange(guards.LockChecks.Select(g => new ReviewGuardRule(ReviewGuardKinds.Checks, ReviewGuardRules.LockChecks, g, layer, index)));
            rules.AddRange(guards.RequiresHumanRaiseOnly.Select(g =>
                new ReviewGuardRule(ReviewGuardKinds.Checks, ReviewGuardRules.RequiresHumanRaiseOnly, g, layer, index)));
            rules.AddRange(guards.LockNodes.Select(n => new ReviewGuardRule(ReviewGuardKinds.Workflow, ReviewGuardRules.LockNodes, n, layer, index)));
            foreach (var (scope, map) in new[] { ("categories", guards.MinTierCategories), ("checks", guards.MinTierChecks), ("paths", guards.MinTierPaths) })
                rules.AddRange(map.Select(m => new ReviewGuardRule(ReviewGuardKinds.Models, ReviewGuardRules.MinModelTier, m.Key, layer, index)
                    { Scope = scope, Tier = m.Value }));
            foreach (var entry in guards.LockAnchors)
            {
                if (ReviewAnchorLock.Parse(entry, layer, index, out var why) is not null)
                    rules.Add(new ReviewGuardRule(ReviewGuardKinds.Prompts, ReviewGuardRules.LockAnchors, entry.Trim(), layer, index));
                else if (index != InstanceIndex)
                    problems.Add($"{layer}: {ReviewBundleLayout.LayerFile} guards.lockAnchors: {why} The entry locks nothing.");
            }

            rules.AddRange(guards.Policy.Select(g => new ReviewGuardRule(ReviewGuardKinds.Policy, ReviewGuardRules.Policy, g.Path, layer, index)
                { Bounds = PolicyBounds(g) }));
        }
    }

    /// <summary>A policy guard's bounds: <c>locked</c>, <c>min 0.5</c>, <c>max 0.8</c>, <c>raise only</c>, <c>lower only</c>.</summary>
    public static string PolicyBounds(ReviewPolicyGuard guard) => string.Join(", ", new[]
    {
        guard.Locked ? "locked" : null,
        guard.Min is { } min ? $"min {min.ToString(CultureInfo.InvariantCulture)}" : null,
        guard.Max is { } max ? $"max {max.ToString(CultureInfo.InvariantCulture)}" : null,
        guard.MinSeverity is { } minSeverity ? $"min {minSeverity}" : null,
        guard.MaxSeverity is { } maxSeverity ? $"max {maxSeverity}" : null,
        guard.RaiseOnly ? "raise only" : null,
        guard.LowerOnly ? "lower only" : null,
    }.Where(b => b is not null));

    /// <summary>The place of a layer (a bundle label, <c>instance</c>, <c>run</c>) in the stack; an unknown label is the run's.</summary>
    public int IndexOf(string? layer)
    {
        if (layer is null)
            return RunIndex;
        if (_indexes.TryGetValue(layer, out var index))
            return index;
        if (layer == InstanceLayer)
            return InstanceIndex;
        return layer == ReviewLayerKinds.Repo || layer.StartsWith("repo@", StringComparison.Ordinal) ? RepoIndex : RunIndex;
    }

    /// <summary>The guard that locks check <paramref name="id"/> for a layer at <paramref name="layerIndex"/>, or null.</summary>
    public ReviewGuardRule? LockedCheck(string id, int layerIndex) =>
        Rules.FirstOrDefault(r => r.Rule == ReviewGuardRules.LockChecks && r.LayerIndex < layerIndex && IdGlob(r.Target, id));

    /// <summary>The guard that keeps check <paramref name="id"/>'s <c>requiresHuman</c> raise-only for a layer at <paramref name="layerIndex"/>.</summary>
    public ReviewGuardRule? HumanRaiseOnly(string id, int layerIndex) =>
        Rules.FirstOrDefault(r => r.Rule is ReviewGuardRules.RequiresHumanRaiseOnly or ReviewGuardRules.LockChecks && r.LayerIndex < layerIndex
            && IdGlob(r.Target, id));

    /// <summary>The guard that locks workflow node <paramref name="node"/> for a layer at <paramref name="layerIndex"/>, or null.</summary>
    public ReviewGuardRule? LockedNode(string node, int layerIndex) =>
        Rules.FirstOrDefault(r => r.Rule == ReviewGuardRules.LockNodes && r.LayerIndex < layerIndex && string.Equals(r.Target, node, StringComparison.Ordinal));

    /// <summary>Every locked node id (whatever layer locks it): a graph a run starts on must keep each the default holds.</summary>
    public IReadOnlyList<ReviewGuardRule> LockedNodes => Rules.Where(r => r.Rule == ReviewGuardRules.LockNodes).ToList();

    /// <summary>
    /// The highest minimum tier that applies to <paramref name="check"/> (by category, id glob or folder glob), with its guard; null for
    /// none. <paramref name="tiers"/> orders the tiers, least capable first (<c>Review:Agents:Tiers</c>).
    /// </summary>
    public ReviewGuardRule? MinTier(ReviewCheck check, IReadOnlyList<string> tiers) => MinTier(check, tiers, null);

    internal ReviewGuardRule? MinTier(ReviewCheck check, IReadOnlyList<string> tiers, ReviewBundleModelResolution? models)
    {
        ReviewGuardRule? best = null;
        var bestRank = -1;
        foreach (var rule in Rules.Where(r => r.Rule == ReviewGuardRules.MinModelTier))
        {
            var matches = rule.Scope switch
            {
                "categories" => string.Equals(rule.Target, check.Category, StringComparison.OrdinalIgnoreCase),
                "checks" => IdGlob(rule.Target, check.Id),
                "paths" => ReviewModelRouting.GlobMatches(rule.Target, ReviewModelRouting.FolderOf(check)),
                _ => false,
            };
            if (!matches)
                continue;
            var rank = ReviewModelTiers.Rank(models?.CanonicalTier(rule.Tier, rule.LayerIndex) ?? rule.Tier, tiers);
            if (rank > bestRank)
            {
                best = rule;
                bestRank = rank;
            }
        }

        return best;
    }

    /// <summary>The prompt anchor locks of every <c>lockAnchors</c> guard (the built-in brief locks are <see cref="ReviewPromptPatchSet.BuiltInLocks"/>).</summary>
    public IReadOnlyList<ReviewAnchorLock> AnchorLocks => Rules.Where(r => r.Rule == ReviewGuardRules.LockAnchors)
        .Select(r => ReviewAnchorLock.Parse(r.Target, r.Layer, r.LayerIndex, out _)).OfType<ReviewAnchorLock>().ToList();

    /// <summary>The policy guards a bundle declares, by bundle label (the instance's are <c>Review:Policy:Guards</c>, read by the policy layering).</summary>
    public IReadOnlyList<ReviewPolicyGuard> PolicyGuardsOf(ReviewBundle bundle) => bundle.Layer().Guards.Policy;

    /// <summary>A check id glob: <c>*</c> any run, <c>?</c> one character, case-insensitive; an id with no wildcard matches itself.</summary>
    public static bool IdGlob(string pattern, string id)
    {
        var glob = pattern.Trim();
        if (glob.IndexOfAny(['*', '?']) < 0)
            return string.Equals(glob, id, StringComparison.OrdinalIgnoreCase);
        var regex = "^" + Regex.Escape(glob).Replace(@"\*", ".*").Replace(@"\?", ".") + "$";
        return Regex.IsMatch(id, regex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}

/// <summary>GitHub #179: how capable a reviewer model choice is, for the minimum tier guard.</summary>
public static class ReviewModelTiers
{
    /// <summary>
    /// A tier's place in <paramref name="tiers"/> (least capable first); a chain named <c>...-&lt;tier&gt;</c> ranks as that tier; a CLI
    /// profile (a full agent) ranks as the most capable tier; anything else ranks lowest (-1), so a minimum tier raises it.
    /// </summary>
    public static int Rank(string? kind, string? name, IReadOnlyList<string> tiers)
    {
        if (string.IsNullOrWhiteSpace(name))
            return -1;
        return kind switch
        {
            ReviewModelChoice.ProfileKind => tiers.Count - 1,
            ReviewModelChoice.ChainKind => tiers.Select((t, i) => (t, i)).Where(x => name.Trim().EndsWith("-" + x.t, StringComparison.OrdinalIgnoreCase))
                .Select(x => x.i).DefaultIfEmpty(-1).Max(),
            _ => Rank(name, tiers),
        };
    }

    public static int Rank(string? tier, IReadOnlyList<string> tiers) =>
        tier is null ? -1 : tiers.ToList().FindIndex(t => string.Equals(t, tier.Trim(), StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// GitHub #179: the guards applied where each kind resolves. Every function refuses (or raises) one change at a time and returns the
/// decisions, so the layer's other changes still apply and the run shows each rejection with the guard and the layers.
/// </summary>
public static class ReviewGuardEnforcement
{
    /// <summary>
    /// GitHub #179 (models): each check whose route (or severity rule tier, when it has no route) is below the minimum tier a guard sets
    /// for its category, id or folder is routed to that tier instead; <paramref name="setBy"/> names the layer that chose the lower route.
    /// </summary>
    internal static IReadOnlyDictionary<string, ReviewModelRoute> ApplyMinTiers(IReadOnlyList<ReviewCheck> checks,
        IReadOnlyDictionary<string, ReviewModelRoute> routes, ReviewGuardSet? guards, IReadOnlyList<string> tiers,
        List<ReviewGuardDecision> decisions, Func<ReviewCheck, ReviewModelRoute?, string>? setBy = null, ReviewBundleModelResolution? models = null)
    {
        if (guards is null || !guards.Any(ReviewGuardKinds.Models))
            return routes;
        var result = new Dictionary<string, ReviewModelRoute>(routes, StringComparer.OrdinalIgnoreCase);
        foreach (var check in checks)
        {
            if (guards.MinTier(check, tiers, models) is not { Tier: { } declared } rule)
                continue;
            var min = models?.CanonicalTier(declared, rule.LayerIndex) ?? declared;
            var route = routes.GetValueOrDefault(check.Id);
            var (kind, name) = route is null ? (ReviewModelChoice.TierKind, ReviewModelRouting.SeverityTier([check])) : (route.Kind, route.Name);
            if (ReviewModelTiers.Rank(kind, name, tiers) >= ReviewModelTiers.Rank(min, tiers))
                continue;
            result[check.Id] = new ReviewModelRoute(ReviewModelChoice.TierKind, min, ReviewModelRoute.GuardSource);
            var layer = setBy?.Invoke(check, route) ?? (route is null ? "system" : route.Source);
            var tried = route is null ? $"the severity rule's tier {name}" : $"{kind} {name} (from {route.Source})";
            decisions.Add(ReviewGuardDecision.Of(rule, layer, check.Id, $"route {kind} {name}", ReviewGuardDecision.Raised,
                $"{layer}: {check.Id} routes to {tried}, below the minimum tier {min} set by {rule.Layer} ({rule.Describe()}); the run uses tier {min}."));
        }

        return result;
    }

    /// <summary>GitHub #179 (checks): a layer's check that replaces a locked one by id is refused; null when it may.</summary>
    public static ReviewGuardDecision? Replace(ReviewGuardSet? guards, string layer, int layerIndex, ReviewCheck existing, ReviewCheck replacement)
    {
        if (guards?.LockedCheck(existing.Id, layerIndex) is not { } rule)
            return null;
        return ReviewGuardDecision.Of(rule, layer, existing.Id, "replace", ReviewGuardDecision.Refused,
            $"{layer}: {replacement.Source} replaces check {existing.Id}, which is locked by {rule.Layer} ({rule.Describe()}); "
            + $"the run keeps the {existing.Layer} definition.");
    }

    /// <summary>GitHub #179 (checks): a run's own check id list may not leave a locked check out; returns the locked checks it would drop.</summary>
    public static IReadOnlyList<(ReviewCheck Check, ReviewGuardRule Rule)> LockedOutOf(ReviewGuardSet? guards, IEnumerable<ReviewCheck> dropped) =>
        guards is null ? [] : dropped.Select(c => (c, guards.LockedCheck(c.Id, ReviewGuardSet.RunIndex))).Where(x => x.Item2 is not null)
            .Select(x => (x.c, x.Item2!)).ToList();
}
