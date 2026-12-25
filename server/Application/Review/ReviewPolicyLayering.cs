using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Settings;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #160: one policy layer above the instance, as a JSON tree in the shape of <see cref="ReviewPolicySettings"/>
/// (camelCase). <paramref name="Strict"/> layers (an API write, run overrides) are refused when they break a guard or the
/// schema; the others (stored layers, the repo file) are left out with a warning. A layer without
/// <paramref name="MayLowerGates"/> may not loosen an approval or human gate.
/// </summary>
public sealed record ReviewPolicyLayerInput(string Layer, string Key, JsonObject Policy, int? Revision = null, bool Strict = false,
    bool MayLowerGates = true, string? Detail = null)
{
    /// <summary>
    /// GitHub #179: the policy guards this layer declares (its <c>layer.yaml</c> <c>guards.policy</c>), which bind every layer after it,
    /// measured from the policy as it stands after this layer. A layer with an empty policy and guards only declares them.
    /// </summary>
    public IReadOnlyList<ReviewPolicyGuard> Guards { get; init; } = [];

    /// <summary>GitHub #197: what the entry says about itself (a named <c>policyPaths</c> entry); null when it says nothing.</summary>
    public ReviewLayerLabel? Label { get; init; }

    /// <summary>
    /// GitHub #196: whether the guards in force bind this layer (they do for every layer above the instance). False only for a risk tier
    /// the instance alone chose (its definition and the declarations that put the change in it), which is the instance's own policy.
    /// </summary>
    public bool Guarded { get; init; } = true;
}

/// <summary>
/// GitHub #160: one effective policy value and the layer it came from (<c>default</c>, <c>instance</c>, <c>org</c>, <c>team</c>,
/// <c>graph</c>, <c>repo</c>, <c>run</c>). GitHub #197: <paramref name="Label"/> is that layer's name, reason and ref, when it has them.
/// </summary>
public sealed record ReviewPolicyValue(string Path, JsonNode? Value, string Source, string? Detail = null, ReviewLayerLabel? Label = null);

/// <summary>GitHub #160: one value that differs between two policy trees (a revision diff).</summary>
public sealed record ReviewPolicyDiffEntry(string Path, JsonNode? Before, JsonNode? After);

/// <summary>
/// GitHub #160: a layer considered for a policy, its stored revision, and whether it was applied. GitHub #197: <paramref name="Label"/>
/// is the layer's name, reason and ref (a named <c>policyPaths</c> entry).
/// </summary>
public sealed record ReviewPolicyAppliedLayer(string Layer, string Key, int? Revision, bool Applied, string? Detail = null, string? Note = null,
    ReviewLayerLabel? Label = null)
{
    /// <summary>GitHub #197: <c>Path policy 'name' applied: reason (ref)</c> for a labelled layer; see <see cref="ReviewLayerLabel.Applied"/>.</summary>
    public string? AppliedSentence(Func<string, string>? text = null, Func<string, string>? link = null) =>
        Label?.Applied(Key.Contains(":policyPaths[", StringComparison.Ordinal) ? "Path policy" : "Policy layer", Detail ?? $"{Layer} {Key}", text, link);
}

/// <summary>
/// GitHub #160: the effective policy of a run (or a preview): its hash, the merged tree, every value with its source layer,
/// the layers considered and any warning (a layer left out). Stamped on the run as JSON.
/// </summary>
public sealed record ReviewResolvedPolicy(string Hash, JsonObject Policy, IReadOnlyList<ReviewPolicyValue> Values,
    IReadOnlyList<ReviewPolicyAppliedLayer> Layers, IReadOnlyList<string> Warnings, string Source)
{
    /// <summary>A layer above the instance was applied: the run reads this policy instead of the live instance policy.</summary>
    [JsonIgnore]
    public bool Layered => Layers.Any(l => l.Applied && l.Layer is not (ReviewPolicyLayering.DefaultLayer or ReviewPolicyLayering.InstanceLayer));

    /// <summary>
    /// GitHub #179: each value a guard refused (the instance's <c>Review:Policy:Guards</c> or a layer's <c>guards.policy</c>): the run uses
    /// the guarded value and the layer's other values; null when no guard acted.
    /// </summary>
    public IReadOnlyList<Layers.ReviewGuardDecision>? Guards { get; init; }

    /// <summary>
    /// GitHub #196: the risk tier the change was put in (its name, reason, the files that put it there, and what its policy block did);
    /// null when no tier is declared, so the stamp of such a run is unchanged.
    /// </summary>
    public ReviewRiskTierOutcome? RiskTier { get; init; }
}

/// <summary>
/// GitHub #160: review policy as layered data. Built-in defaults &lt; instance settings &lt; org &lt; team &lt; workflow graph
/// &lt; repo file (and its path entries) &lt; run overrides, merged by key: objects merge per property, lists with a natural
/// key (post rows by <c>round</c>, simple-change rules by <c>id</c>, shipped sources by <c>sourceRepo</c>, any list whose rows
/// all carry <c>id</c>) merge row by row, and other lists replace. A list can say so itself: <c>{ "$replace": [...] }</c>,
/// <c>{ "$merge": [...] }</c> or <c>{ "$mode": "replace" | "merge", "items": [...] }</c>; a keyed row with
/// <c>"$delete": true</c> drops that row. Pure: the I/O is <see cref="ReviewPolicyResolver"/>.
/// </summary>
public static class ReviewPolicyLayering
{
    public const string DefaultLayer = "default";
    public const string InstanceLayer = "instance";
    public const string OrgLayer = "org";
    public const string TeamLayer = "team";

    /// <summary>GitHub #174: a language/framework facet bundle's policy, between the team and the graph layers.</summary>
    public const string FacetLayer = "facet";
    public const string GraphLayer = "graph";
    public const string RepoLayer = "repo";
    public const string RunLayer = "run";

    /// <summary>GitHub #196: the risk tier's policy block, after the repo file and before the run overrides.</summary>
    public const string RiskTierLayer = "tier";

    /// <summary>The stored layer scopes, narrowest last.</summary>
    public static readonly IReadOnlyList<string> StoredScopes = [OrgLayer, TeamLayer, GraphLayer];

    /// <summary>
    /// Keys only the instance sets: the credential profile is chosen at intake by its own rules (GitHub #157). GitHub #196: the risk
    /// tiers' label and fact rules and whether they may lower a tier are the instance's (an administrator's) rules.
    /// </summary>
    public static readonly IReadOnlyList<string> InstanceOnlyKeys =
        ["credentialProfile", "riskTiers.labelRules", "riskTiers.factRules", "riskTiers.sourcesMayLower"];

    private static readonly IReadOnlyDictionary<string, string> ListKeys = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["post"] = "round",
        ["simpleChange"] = "id",
        ["shippedSources"] = "sourceRepo",
        // GitHub #232: package sources merge by id prefix.
        ["packageSources"] = "idPrefix",
        // GitHub #196: riskTiers.tiers rows merge by tier name.
        ["tiers"] = "name",
        // GitHub #280: queue filters merge by name.
        ["queueFilters"] = "name",
        ["queueSections"] = "name",
        // GitHub #388: replyIntent.outcomes rows merge by outcome name.
        ["outcomes"] = "name",
    };

    private static readonly string[] Severities = ["nit", "minor", "major", "blocker"];

    /// <summary>The tree form: camelCase, nulls kept, only settable members, no instance-only plumbing (repos, guards).</summary>
    internal static readonly JsonSerializerOptions TreeJson = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { SettableMembersOnly } },
    };

    private static readonly JsonSerializerOptions RawTreeJson = new(TreeJson) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>How a <see cref="ReviewResolvedPolicy"/> is stamped on a run and returned by the API.</summary>
    public static readonly JsonSerializerOptions StampJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static void SettableMembersOnly(JsonTypeInfo info)
    {
        if (info.Kind != JsonTypeInfoKind.Object)
            return;
        for (var i = info.Properties.Count - 1; i >= 0; i--)
        {
            var property = info.Properties[i];
            if (property.Set is null || info.Type == typeof(ReviewPolicySettings)
                && property.Name is "repos" or "guards" or "mergeLists" or "layeredSource")
                info.Properties.RemoveAt(i);
        }
    }

    /// <summary>
    /// The tree of <paramref name="settings"/>. Materialised, the default lists (rounds, categories, sizes, contract globs) are
    /// written out, so a layer above can merge into them by key.
    /// </summary>
    public static JsonObject Tree(ReviewPolicySettings settings, bool materialize = true)
    {
        var tree = Reparse(JsonSerializer.SerializeToNode(settings, materialize ? TreeJson : RawTreeJson)!.AsObject());
        if (!materialize)
            return tree;
        tree["post"] = Reparse(JsonSerializer.SerializeToNode(settings.EffectivePost, TreeJson));
        tree["bypassCategories"] = Strings(settings.EffectiveBypassCategories);
        tree["humanRequiredCategories"] = Strings(settings.EffectiveHumanRequiredCategories);
        tree["largeSizes"] = Strings(settings.EffectiveLargeSizes);
        tree["contractGlobs"] = Strings(settings.EffectiveContractGlobs);
        return tree;

        static JsonArray Strings(IEnumerable<string> values) => new(values.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray());
    }

    /// <summary>The settings a tree describes; throws <see cref="JsonException"/> for an unknown key or a value of the wrong type.</summary>
    public static ReviewPolicySettings ToSettings(JsonObject tree, string? source = null)
    {
        var settings = tree.Deserialize<ReviewPolicySettings>(TreeJson) ?? new ReviewPolicySettings();
        settings.OnFailure = IgnoreCase(settings.OnFailure);
        settings.GatesOff = IgnoreCase(settings.GatesOff);
        settings.Repos = new(StringComparer.OrdinalIgnoreCase);
        settings.Guards = [];
        settings.OwnGroupChecks ??= [];
        settings.ApprovalExtensionCalls ??= [];
        settings.AuthorMayDecideRepos ??= [];
        settings.FixVerify ??= new();
        settings.ReplyIntent ??= new();
        if (settings.FileConventions is { } conventions)
        {
            conventions.RuleSeverities = IgnoreCase(conventions.RuleSeverities);
            conventions.Rules = IgnoreCase(conventions.Rules);
        }
        if (settings.Sarif is { } sarif)
            sarif.LevelSeverities = IgnoreCase(sarif.LevelSeverities);
        if (settings.Facts is { } facts)
            facts.Apps = IgnoreCase(facts.Apps);
        settings.LayeredSource = source;
        return settings;

        static Dictionary<string, T> IgnoreCase<T>(Dictionary<string, T>? values)
        {
            var result = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, value) in values ?? [])
                result[key] = value;
            return result;
        }
    }

    /// <summary>The policy a stamped run reads, or null for a run whose stamp applied no layer above the instance (or none).</summary>
    public static ReviewPolicySettings? LayeredPolicyOf(string? stampJson)
    {
        try
        {
            return ReadStamp(stampJson) is { Layered: true } stamp ? ToSettings(stamp.Policy, stamp.Source) : null;
        }
        catch (JsonException)
        {
            // An unreadable stamp leaves the run on the instance policy rather than failing every step.
            return null;
        }
    }

    /// <summary>A stamp as written by <see cref="StampOf"/>, with each value filled in again from the tree.</summary>
    public static ReviewResolvedPolicy? ReadStamp(string? stampJson)
    {
        if (string.IsNullOrWhiteSpace(stampJson) || JsonSerializer.Deserialize<ReviewResolvedPolicy>(stampJson, StampJson) is not { } stamp)
            return null;
        var values = LeafMap(stamp.Policy);
        return stamp with
        {
            Values = stamp.Values.Select(v => v with { Value = values.GetValueOrDefault(v.Path)?.DeepClone() }).ToList(),
        };
    }

    /// <summary>
    /// GitHub #197: the applied layers of a run's stamp that carry a label (a named <c>policyPaths</c> entry), in layer order; empty for
    /// none, no stamp or an unreadable one.
    /// </summary>
    public static IReadOnlyList<ReviewPolicyAppliedLayer> LabelledLayersOf(string? stampJson)
    {
        if (string.IsNullOrWhiteSpace(stampJson) || !stampJson.Contains("\"label\"", StringComparison.Ordinal))
            return [];
        try
        {
            // GitHub #196: the risk tier's layer is named by its own sentence (RiskTierOf), with its files and effect.
            return JsonSerializer.Deserialize<ReviewResolvedPolicy>(stampJson, StampJson)?.Layers
                .Where(l => l.Applied && l.Label is { IsEmpty: false } && l.Layer != RiskTierLayer).ToList() ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>GitHub #196: the risk tier stamped on a run; null for none, no stamp or an unreadable one.</summary>
    public static ReviewRiskTierOutcome? RiskTierOf(string? stampJson)
    {
        if (string.IsNullOrWhiteSpace(stampJson) || !stampJson.Contains("\"riskTier\"", StringComparison.Ordinal))
            return null;
        try
        {
            return JsonSerializer.Deserialize<ReviewResolvedPolicy>(stampJson, StampJson)?.RiskTier;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// GitHub #197: <see cref="LabelledLayersOf"/> as plain sentences (<c>Path policy 'name' applied: reason (ref)</c>), for records. GitHub
    /// #196: a noteworthy risk tier comes first (<c>Risk tier 'low' applied: ...</c>).
    /// </summary>
    public static IReadOnlyList<string> LabelledSentencesOf(string? stampJson) =>
        (RiskTierOf(stampJson) is { Noteworthy: true } tier ? [tier.Sentence()] : Array.Empty<string>())
            .Concat(LabelledLayersOf(stampJson).Select(l => l.AppliedSentence()!)).ToList();

    /// <summary>The stamp stored on a run: the values carry their path and source only (the tree holds each value once).</summary>
    public static string StampOf(ReviewResolvedPolicy resolved) =>
        JsonSerializer.Serialize(resolved with { Values = resolved.Values.Select(v => v with { Value = null }).ToList() }, StampJson);

    public static string Hash(JsonNode tree) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(tree.ToJsonString())));

    /// <summary>
    /// Resolves <paramref name="layers"/> (narrowest last) over the built-in defaults and the instance policy for
    /// <paramref name="repo"/> (with its <c>Review:Policy:Repos</c> entry). Throws <see cref="BadRequestException"/> (a broken
    /// guard or schema) or <see cref="ForbiddenException"/> (a gate lowered without permission) for a strict layer.
    /// </summary>
    public static ReviewResolvedPolicy Resolve(ReviewPolicySettings instance, string? repo, IReadOnlyList<ReviewPolicyLayerInput> layers)
    {
        var defaults = Tree(new ReviewPolicySettings());
        var (effective, instanceSource) = repo is null ? new ReviewEffectivePolicy(instance, InstanceLayer) : instance.ForRepo(repo);
        var instanceTree = InstanceTree(effective);
        var plainTree = ReferenceEquals(effective, instance) ? instanceTree : InstanceTree(instance);

        var defaultValues = LeafMap(defaults);
        var plainValues = LeafMap(plainTree);
        var instanceValues = LeafMap(instanceTree);
        var sources = new Dictionary<string, (string Source, string? Detail, ReviewLayerLabel? Label)>(StringComparer.Ordinal);
        foreach (var (path, value) in instanceValues)
        {
            sources[path] = defaultValues.TryGetValue(path, out var builtIn) && JsonNode.DeepEquals(builtIn, value)
                ? (DefaultLayer, null, null)
                : (InstanceLayer, plainValues.TryGetValue(path, out var plain) && JsonNode.DeepEquals(plain, value)
                    ? ReviewPolicySettings.SectionName : instanceSource == InstanceLayer ? ReviewPolicySettings.SectionName : instanceSource, null);
        }

        var applied = new List<ReviewPolicyAppliedLayer>
        {
            new(DefaultLayer, "built-in", null, true),
            new(InstanceLayer, instanceSource, null, true, instanceSource == InstanceLayer ? ReviewPolicySettings.SectionName : instanceSource),
        };
        var warnings = new List<string>();
        var current = instanceTree;
        var baseline = layers.Count == 0 ? [] : Problems(ToSettings(instanceTree)).ToHashSet(StringComparer.Ordinal);
        // GitHub #179: the guards in force, each measured from the policy as its layer left it: the instance's first, then each layer's own.
        var active = new List<ActiveGuard>();
        for (var i = 0; i < (instance.Guards?.Count ?? 0); i++)
            active.Add(new(instance.Guards![i], $"{ReviewPolicySettings.SectionName}:Guards:{i}", InstanceLayer, instanceValues));
        var decisions = new List<Layers.ReviewGuardDecision>();
        foreach (var layer in layers)
        {
            var label = layer.Detail ?? $"{layer.Layer} {layer.Key}";
            var policy = Reparse(layer.Policy);
            // A layer that only declares guards (layer.yaml with no policy.yaml) changes nothing and is not an applied layer.
            if (policy.Count == 0 && layer.Guards.Count > 0)
            {
                Declare(layer, label, current);
                continue;
            }

            var problems = new List<string>();
            var forbidden = new List<string>();
            foreach (var key in InstanceOnlyKeys.Where(k => Has(policy, k)))
                problems.Add($"{label}: {key} is not a layered setting (only the instance and the run's own field choose it).");

            JsonObject candidate;
            try
            {
                candidate = Merge(current, policy)!.AsObject();
            }
            catch (InvalidOperationException ex)
            {
                Reject(layer, label, [$"{label}: {ex.Message}"], [], warnings, applied);
                continue;
            }

            var candidateValues = LeafMap(candidate);
            var touched = Leaves(policy).Select(l => l.Path).Distinct(StringComparer.Ordinal)
                .Where(candidateValues.ContainsKey).Select(path => (path, candidateValues[path])).ToList();
            // GitHub #196: a risk tier the instance alone chose is the instance's own policy; the guards bind every other layer.
            var violations = layer.Guarded ? GuardViolations(active, touched, label).ToList() : [];
            // GitHub #179: a stored layer or file (not strict) loses only the values a guard refuses; the run uses the guarded value for
            // each and the layer's other values. A strict layer (an API write, run overrides) is refused whole with every violation.
            if (violations.Count > 0 && !layer.Strict && Revert(candidate, current, violations.Select(v => v.Path)) is { } reverted)
            {
                var before = LeafMap(current);
                foreach (var violation in violations)
                {
                    decisions.Add(new Layers.ReviewGuardDecision(Layers.ReviewGuardKinds.Policy,
                        $"{Layers.ReviewGuardRules.Policy} {violation.Guard.Guard.Path} ({Layers.ReviewGuardSet.PolicyBounds(violation.Guard.Guard)})",
                        violation.Guard.Layer, label, violation.Path, $"set {Show(violation.Value)}", Layers.ReviewGuardDecision.Refused)
                        { Message = $"{violation.Message} The run uses {Show(before.GetValueOrDefault(violation.Path))}." });
                    warnings.Add($"{violation.Message} The guard refused this value; the run uses {Show(before.GetValueOrDefault(violation.Path))}.");
                }

                var refusedPaths = violations.Select(v => v.Path).ToHashSet(StringComparer.Ordinal);
                candidate = reverted;
                candidateValues = LeafMap(candidate);
                touched = touched.Where(t => !refusedPaths.Contains(t.path)).Where(t => candidateValues.ContainsKey(t.path))
                    .Select(t => (t.path, candidateValues[t.path])).ToList();
                violations.Clear();
                if (touched.Count == 0)
                {
                    applied.Add(new(layer.Layer, layer.Key, layer.Revision, false, layer.Detail, "every value refused by guards", layer.Label));
                    Declare(layer, label, current);
                    continue;
                }
            }

            foreach (var violation in violations)
            {
                problems.Add(violation.Message);
                decisions.Add(new Layers.ReviewGuardDecision(Layers.ReviewGuardKinds.Policy,
                    $"{Layers.ReviewGuardRules.Policy} {violation.Guard.Guard.Path} ({Layers.ReviewGuardSet.PolicyBounds(violation.Guard.Guard)})",
                    violation.Guard.Layer, label, violation.Path, $"set {Show(violation.Value)}", Layers.ReviewGuardDecision.Refused)
                    { Message = $"{violation.Message} The layer was left out." });
            }

            if (!layer.MayLowerGates)
                forbidden.AddRange(Loosened(current, candidate).Select(p => $"{label}: {p} needs a review policy administrator."));
            try
            {
                // Only what the layer brings: a problem the instance policy already has is the instance's own.
                problems.AddRange(Problems(ToSettings(candidate)).Except(baseline).Select(p => $"{label}: {p}"));
            }
            catch (JsonException ex)
            {
                problems.Add($"{label}: {(ex.Path is { Length: > 1 } at ? $"{at.TrimStart('$', '.')}: " : "")}{FirstLine(ex.Message)}");
            }

            if (problems.Count > 0 || forbidden.Count > 0)
            {
                Reject(layer, label, problems, forbidden, warnings, applied);
                continue;
            }

            current = candidate;
            foreach (var (path, _) in touched)
                sources[path] = (layer.Layer, label, layer.Label);
            applied.Add(new(layer.Layer, layer.Key, layer.Revision, true, layer.Detail,
                decisions.Any(d => d.Layer == label) ? "guards refused some values" : null, layer.Label));
            Declare(layer, label, current);
        }

        var values = Leaves(current).Select(leaf => sources.TryGetValue(leaf.Path, out var source)
            ? new ReviewPolicyValue(leaf.Path, leaf.Value?.DeepClone(), source.Source, source.Detail, source.Label)
            : new ReviewPolicyValue(leaf.Path, leaf.Value?.DeepClone(), DefaultLayer)).ToList();
        var upper = applied.Where(a => a.Applied && a.Layer is not (DefaultLayer or InstanceLayer)).Select(a => a.Detail ?? $"{a.Layer} {a.Key}").ToList();
        var label2 = upper.Count == 0 ? instanceSource : $"{instanceSource} + {string.Join(" + ", upper)}";
        return new ReviewResolvedPolicy(Hash(current), current, values, applied, warnings, label2) { Guards = decisions.Count == 0 ? null : decisions };

        // GitHub #179: the layer's own guards bind the layers after it, measured from the policy as it stands now.
        void Declare(ReviewPolicyLayerInput layer, string label, JsonObject now)
        {
            if (layer.Guards.Count == 0)
                return;
            var at = LeafMap(now);
            var owner = label.EndsWith(" guards", StringComparison.Ordinal) ? label[..^" guards".Length] : label;
            for (var i = 0; i < layer.Guards.Count; i++)
                active.Add(new(layer.Guards[i], $"{Layers.ReviewBundleLayout.LayerFile} guards.policy[{i}]", owner, at));
        }
    }

    /// <summary>GitHub #179: a policy guard in force: the guard, where it is declared, the layer that set it, and the values it is measured from.</summary>
    private sealed record ActiveGuard(ReviewPolicyGuard Guard, string Key, string Layer, IReadOnlyDictionary<string, JsonNode?> Baseline);

    private sealed record Violation(ActiveGuard Guard, string Path, JsonNode? Value, string Message);

    /// <summary>
    /// GitHub #179: <paramref name="candidate"/> with each of <paramref name="paths"/> set back to its value in <paramref name="current"/>
    /// (removed where it had none), or null when a path cannot be set back (the caller leaves the whole layer out).
    /// </summary>
    private static JsonObject? Revert(JsonObject candidate, JsonObject current, IEnumerable<string> paths)
    {
        var result = candidate.DeepClone().AsObject();
        var before = LeafMap(current);
        foreach (var path in paths.Distinct(StringComparer.Ordinal))
        {
            if (!SetAt(result, Segments(path), before.TryGetValue(path, out var value) ? value?.DeepClone() : null, before.ContainsKey(path)))
                return null;
        }

        return result;
    }

    private static bool SetAt(JsonObject tree, List<string> segments, JsonNode? value, bool exists)
    {
        JsonNode? node = tree;
        for (var i = 0; i < segments.Count - 1; i++)
        {
            node = Step(node, segments[i]);
            if (node is null)
                return false;
        }

        if (node is not JsonObject parent || segments.Count == 0 || segments[^1].StartsWith('['))
            return false;
        if (exists)
            parent[segments[^1]] = value;
        else
            parent.Remove(segments[^1]);
        return true;

        static JsonNode? Step(JsonNode? at, string segment)
        {
            if (!segment.StartsWith('['))
                return at is JsonObject o ? o[segment] : null;
            var inner = segment.Trim('[', ']');
            var eq = inner.IndexOf('=');
            if (eq <= 0 || at is not JsonArray rows)
                return null;
            var (key, id) = (inner[..eq], inner[(eq + 1)..]);
            return rows.OfType<JsonObject>().FirstOrDefault(r => r[key] is { } k && KeyText(k) == id);
        }
    }

    private static void Reject(ReviewPolicyLayerInput layer, string label, List<string> problems, List<string> forbidden, List<string> warnings,
        List<ReviewPolicyAppliedLayer> applied)
    {
        if (layer.Strict)
        {
            if (problems.Count == 0)
                throw new ForbiddenException(string.Join(" ", forbidden), "review_policy_admin_required");
            throw new BadRequestException(string.Join(" ", problems.Concat(forbidden)), "review_policy_rejected");
        }

        warnings.Add($"{label} was left out: {string.Join(" ", problems.Concat(forbidden))}");
        applied.Add(new(layer.Layer, layer.Key, layer.Revision, false, layer.Detail, "left out", layer.Label));
    }

    private static JsonObject InstanceTree(ReviewPolicySettings settings) =>
        settings.MergeLists ? Merge(Tree(new ReviewPolicySettings()), Tree(settings, materialize: false))!.AsObject() : Tree(settings);

    private static string FirstLine(string text) => text.Split('\n')[0].Trim();

    // ---- Merge ----

    /// <summary><paramref name="over"/> merged onto <paramref name="baseNode"/> by key (see the class summary); neither is changed.</summary>
    public static JsonNode? Merge(JsonNode? baseNode, JsonNode? over, string name = "")
    {
        if (over is null)
            return null;
        if (ListDirective(over) is { } directive)
        {
            return directive.Mode == "merge" && baseNode is JsonArray existing
                ? MergeList(existing, directive.Items, name)
                : CleanList(directive.Items);
        }

        if (over is JsonObject overObject)
        {
            var result = baseNode is JsonObject baseObject ? baseObject.DeepClone().AsObject() : new JsonObject();
            foreach (var (key, value) in overObject)
            {
                if (key.StartsWith('$'))
                    throw new InvalidOperationException($"{key} is only allowed on a list or a keyed row.");
                result[key] = Merge(result[key], value, key);
            }
            return result;
        }

        if (over is JsonArray overArray)
            return baseNode is JsonArray baseArray && KeyName(name, baseArray, overArray) is not null
                ? MergeList(baseArray, overArray, name)
                : CleanList(overArray);
        return over.DeepClone();
    }

    private sealed record Directive(string Mode, JsonArray Items);

    private static Directive? ListDirective(JsonNode? node)
    {
        if (node is not JsonObject o)
            return null;
        if (o.Count == 1 && o["$replace"] is JsonArray replace)
            return new("replace", replace);
        if (o.Count == 1 && o["$merge"] is JsonArray merge)
            return new("merge", merge);
        if (o.Count == 2 && o["items"] is JsonArray items && o["$mode"] is JsonValue mode && mode.GetValueKind() == JsonValueKind.String)
        {
            var text = mode.GetValue<string>();
            return text is "replace" or "merge" ? new(text, items) : throw new InvalidOperationException($"$mode '{text}' is not replace or merge.");
        }
        return null;
    }

    private static JsonArray CleanList(JsonArray items) =>
        new(items.Where(item => !IsDeleted(item)).Select(item => item is JsonObject row ? Merge(null, WithoutDelete(row)) : Merge(null, item)).ToArray());

    private static JsonArray MergeList(JsonArray baseArray, JsonArray items, string name)
    {
        var key = KeyName(name, baseArray, items);
        var result = new JsonArray(baseArray.Select(item => item?.DeepClone()).ToArray());
        foreach (var item in items)
        {
            if (key is not null && item is JsonObject row && row[key] is { } id)
            {
                var index = IndexOf(result, key, id);
                if (IsDeleted(row))
                {
                    if (index >= 0)
                        result.RemoveAt(index);
                    continue;
                }

                var merged = Merge(index >= 0 ? result[index] : null, WithoutDelete(row));
                if (index >= 0)
                    result[index] = merged;
                else
                    result.Add(merged);
            }
            else if (!result.Any(existing => JsonNode.DeepEquals(existing, item)))
            {
                result.Add(Merge(null, item));
            }
        }
        return result;
    }

    private static string? KeyName(string name, JsonArray first, JsonArray second)
    {
        var rows = first.Concat(second).ToList();
        if (rows.Count == 0 || rows.Any(row => row is not JsonObject))
            return ListKeys.TryGetValue(name, out var known) && rows.Count == 0 ? known : null;
        if (ListKeys.TryGetValue(name, out var key))
            return rows.All(row => row!.AsObject().ContainsKey(key)) ? key : null;
        return rows.All(row => row!.AsObject()["id"] is JsonValue) ? "id" : null;
    }

    private static int IndexOf(JsonArray rows, string key, JsonNode id)
    {
        for (var i = 0; i < rows.Count; i++)
        {
            if (rows[i] is JsonObject row && row[key] is { } value && KeyText(value) == KeyText(id))
                return i;
        }
        return -1;
    }

    private static bool IsDeleted(JsonNode? node) =>
        node is JsonObject row && row["$delete"] is JsonValue flag && flag.GetValueKind() == JsonValueKind.True;

    private static JsonObject WithoutDelete(JsonObject row)
    {
        var copy = row.DeepClone().AsObject();
        copy.Remove("$delete");
        return copy;
    }

    private static string KeyText(JsonNode node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : node.ToJsonString();

    private static JsonObject Reparse(JsonObject node) => JsonNode.Parse(node.ToJsonString())!.AsObject();

    private static JsonNode? Reparse(JsonNode? node) => node is null ? null : JsonNode.Parse(node.ToJsonString());

    // ---- Leaves ----

    /// <summary>
    /// Every value of a tree by path: <c>approval.blockMinConfidence</c>, keyed rows as <c>post[round=1].minConfidence</c>, and
    /// any other list (or an empty object) as one value.
    /// </summary>
    public static IReadOnlyList<(string Path, JsonNode? Value)> Leaves(JsonNode? tree)
    {
        var leaves = new List<(string, JsonNode?)>();
        Walk(tree, "", "", leaves);
        return leaves;
    }

    private static Dictionary<string, JsonNode?> LeafMap(JsonNode? tree)
    {
        var map = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (var (path, value) in Leaves(tree))
            map[path] = value;
        return map;
    }

    private static void Walk(JsonNode? node, string path, string name, List<(string, JsonNode?)> leaves)
    {
        if (ListDirective(node) is { } directive)
            node = directive.Items;
        switch (node)
        {
            case JsonObject o when o.Count > 0:
                foreach (var (key, value) in o)
                    Walk(value, path.Length == 0 ? key : $"{path}.{key}", key, leaves);
                return;
            case JsonArray a when a.Count > 0 && KeyName(name, a, a) is { } key:
                foreach (var row in a.OfType<JsonObject>().Where(row => !IsDeleted(row)))
                {
                    var rowPath = $"{path}[{key}={KeyText(row[key]!)}]";
                    leaves.Add(($"{rowPath}.{key}", row[key]));
                    foreach (var (field, value) in row)
                    {
                        if (field != key && field != "$delete")
                            Walk(value, $"{rowPath}.{field}", field, leaves);
                    }
                }
                return;
            default:
                // An empty root (a deleted layer) has no values; an empty object below it is one value.
                if (path.Length > 0)
                    leaves.Add((path, node));
                return;
        }
    }

    /// <summary>GitHub #160: what changed between two trees, path by path (a revision diff).</summary>
    public static IReadOnlyList<ReviewPolicyDiffEntry> Diff(JsonNode? before, JsonNode? after)
    {
        var a = LeafMap(before);
        var b = LeafMap(after);
        return a.Keys.Union(b.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Where(path => !(a.TryGetValue(path, out var x) && b.TryGetValue(path, out var y) && JsonNode.DeepEquals(x, y)))
            .Select(path => new ReviewPolicyDiffEntry(path, a.GetValueOrDefault(path)?.DeepClone(), b.GetValueOrDefault(path)?.DeepClone())).ToList();
    }

    // ---- Guards and gates ----

    /// <summary>
    /// GitHub #160, #179: each value of <paramref name="touched"/> a guard in force refuses, with a message naming the path, the value, the
    /// guard, where it is declared and the layer that set it (<c>the instance</c> for <c>Review:Policy:Guards</c>). One per path.
    /// </summary>
    private static IEnumerable<Violation> GuardViolations(IReadOnlyList<ActiveGuard> guards, IReadOnlyList<(string Path, JsonNode? Value)> touched, string label)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var active in guards)
        {
            var guard = active.Guard;
            var pattern = Segments(guard.Path ?? "");
            var key = active.Key;
            var owner = active.Layer == InstanceLayer ? "the instance" : active.Layer;
            var at = active.Layer == InstanceLayer ? "the instance" : $"the {active.Layer}";
            foreach (var (path, value) in touched)
            {
                if (seen.Contains(path) || !Matches(pattern, Segments(path)))
                    continue;
                active.Baseline.TryGetValue(path, out var before);
                string? message = null;
                if (guard.Locked && !JsonNode.DeepEquals(before, value))
                    message = $"{label}: {path} is locked by {owner} ({key}) at {Show(before)}; {Show(value)} is refused.";
                else if (Number(value) is { } number)
                {
                    if (guard.Min is { } min && number < min)
                        message = $"{label}: {path} = {Show(value)} is below {(active.Layer == InstanceLayer ? "the instance" : $"{owner}'s")} minimum {min.ToString(CultureInfo.InvariantCulture)} ({key}).";
                    else if (guard.Max is { } max && number > max)
                        message = $"{label}: {path} = {Show(value)} is above {(active.Layer == InstanceLayer ? "the instance" : $"{owner}'s")} maximum {max.ToString(CultureInfo.InvariantCulture)} ({key}).";
                    else if (Number(before) is { } was && (guard.RaiseOnly && number < was || guard.LowerOnly && number > was))
                        message = $"{label}: {path} may only be {(guard.RaiseOnly ? "raised" : "lowered")} from {at} value {Show(before)} ({key}); {Show(value)} is refused.";
                }
                else if (SeverityRank(value) is >= 0 and var rank)
                {
                    // GitHub #196: a severity (approval.blockAtLeast, post[*].minSeverity) is bounded by its rank, nit < minor < major < blocker
                    // (< none, GitHub #249: approval.blockAtLeast none, so a MaxSeverity guard caps it).
                    var whose = active.Layer == InstanceLayer ? "the instance" : $"{owner}'s";
                    if (guard.MaxSeverity is { } maxSeverity && Array.IndexOf(Severities, maxSeverity) is >= 0 and var maxRank && rank > maxRank)
                        message = $"{label}: {path} = {Show(value)} is above {whose} maximum severity {maxSeverity} ({key}).";
                    else if (guard.MinSeverity is { } minSeverity && Array.IndexOf(Severities, minSeverity) is >= 0 and var minRank && rank < minRank)
                        message = $"{label}: {path} = {Show(value)} is below {whose} minimum severity {minSeverity} ({key}).";
                    else if (SeverityRank(before) is >= 0 and var was && (guard.RaiseOnly && rank < was || guard.LowerOnly && rank > was))
                        message = $"{label}: {path} may only be {(guard.RaiseOnly ? "raised" : "lowered")} from {at} value {Show(before)} ({key}); {Show(value)} is refused.";
                }
                else if (DeckRank(path, value) is >= 0 and var deckRank)
                {
                    // GitHub #218: deck generation is ordered never < lazy < auto; an unset value below reads as lazy, the default.
                    var was = before is null ? ReviewDeckGenerationMode.Rank(ReviewDeckGenerationMode.Lazy) : DeckRank(path, before);
                    if (was >= 0 && (guard.RaiseOnly && deckRank < was || guard.LowerOnly && deckRank > was))
                        message = $"{label}: {path} may only be {(guard.RaiseOnly ? "raised" : "lowered")} from {at} value {Show(before)} ({key}); {Show(value)} is refused.";
                }
                else if (Flag(value) is { } flag && Flag(before) is { } wasSet
                         && (guard.RaiseOnly && wasSet && !flag || guard.LowerOnly && !wasSet && flag))
                {
                    message = $"{label}: {path} may only be {(guard.RaiseOnly ? "raised" : "lowered")} from {at} value {Show(before)} ({key}).";
                }
                else if (value is JsonArray list && before is JsonArray prior)
                {
                    if (guard.RaiseOnly && prior.FirstOrDefault(item => !list.Any(x => JsonNode.DeepEquals(x, item))) is { } removed)
                        message = $"{label}: {path} may only add to {at} list ({key}); removing {Show(removed)} is refused.";
                    else if (guard.LowerOnly && list.FirstOrDefault(item => !prior.Any(x => JsonNode.DeepEquals(x, item))) is { } added)
                        message = $"{label}: {path} may only remove from {at} list ({key}); adding {Show(added)} is refused.";
                }

                if (message is not null && seen.Add(path))
                    yield return new Violation(active, path, value, message);
            }
        }
    }

    private enum Loosen { Up, ListRemove, ListAdd, Severity, AnyChange, TurnOff, TurnOn, TurnOffDefaultOn, ChecksMode, DeletedWeight, OutOfDiffMode, OutOfDiffSeverity }

    /// <summary>The approval and human gates, and which way a change lowers each.</summary>
    private static readonly (string Path, Loosen How)[] Gates =
    [
        ("humanRequiredCategories", Loosen.ListRemove),
        ("largeSizes", Loosen.ListRemove),
        // GitHub #338: a lower weight for deleted files keeps more PRs under LargeSizes.
        ("sizeCountDeletedFiles", Loosen.DeletedWeight),
        ("bypassCategories", Loosen.ListRemove),
        ("humanRequiredExternalContractAtLeast", Loosen.Up),
        ("humanRequiredReversalAtLeast", Loosen.Up),
        ("humanRequiredConcededDisputesAtLeast", Loosen.Up),
        ("humanRequiredWhenUnverifiedHighSeverity", Loosen.TurnOff),
        ("humanGateAfterBotOnlyRounds", Loosen.Up),
        ("approval.blockAtLeast", Loosen.Severity),
        ("approval.blockMinConfidence", Loosen.Up),
        ("verifyDropBelow", Loosen.Up),
        ("factsDropBelow", Loosen.Up),
        // GitHub #348: raising the threshold makes more out-of-diff findings nonblocking.
        ("worthSummaryBelow", Loosen.Up),
        // GitHub #267: a major the verifier rates below this is advice that does not block.
        ("worthAdviceBelow", Loosen.Up),
        // GitHub #381: a less strict mode lets the bot approve over a finding outside the diff; raising the severity asks a person less often.
        ("outOfDiffFindings", Loosen.OutOfDiffMode),
        ("outOfDiffBlockAtLeast", Loosen.OutOfDiffSeverity),
        ("simpleChange", Loosen.AnyChange),
        ("gatesOff", Loosen.AnyChange),
        ("authorMayDecideRepos", Loosen.ListAdd),
        ("noHuman", Loosen.AnyChange),
        ("fixVerify.trustAuthorFixed", Loosen.TurnOn),
        // GitHub #266 point 5: an outdated lean below the bar on a gone line is advice that does not block.
        ("fixVerify.outdatedLeanAdvice", Loosen.TurnOn),
        ("disputes.authorAcceptsRisk", Loosen.AnyChange),
        // GitHub #254: accept settles an agreed non-blocker without a fix.
        ("disputes.acceptedReply", Loosen.AnyChange),
        // GitHub #299: bot approval waits for the status checks; off (or all -> required), a failed check not blocking, or an ignored
        // check lets it approve sooner.
        ("waitForChecks", Loosen.ChecksMode),
        ("failedChecksBlock", Loosen.TurnOffDefaultOn),
        ("ignoreChecks", Loosen.ListAdd),
    ];

    /// <summary>The gates <paramref name="after"/> lowers against <paramref name="before"/>, described.</summary>
    public static IReadOnlyList<string> Loosened(JsonObject before, JsonObject after)
    {
        var lowered = new List<string>();
        foreach (var (path, how) in Gates)
        {
            var was = At(before, path);
            var now = At(after, path);
            if (JsonNode.DeepEquals(was, now))
                continue;
            var lower = how switch
            {
                Loosen.Up => Number(now) is { } n ? Number(was) is not { } w || n > w : false,
                Loosen.Severity => SeverityRank(now) > SeverityRank(was),
                Loosen.ListRemove => (was as JsonArray ?? []).Any(item => !(now as JsonArray ?? []).Any(x => JsonNode.DeepEquals(x, item))),
                Loosen.ListAdd => (now as JsonArray ?? []).Any(item => !(was as JsonArray ?? []).Any(x => JsonNode.DeepEquals(x, item))),
                Loosen.TurnOff => Flag(was) == true && Flag(now) != true,
                Loosen.TurnOn => Flag(was) != true && Flag(now) == true,
                Loosen.TurnOffDefaultOn => (Flag(was) ?? true) && Flag(now) == false,
                Loosen.ChecksMode => ChecksModeRank(now) < ChecksModeRank(was),
                Loosen.OutOfDiffMode => ReviewOutOfDiff.Rank(Text(now)) < ReviewOutOfDiff.Rank(Text(was)),
                Loosen.OutOfDiffSeverity => SeverityRank(now ?? "blocker") > SeverityRank(was ?? "blocker"),
                Loosen.DeletedWeight => ReviewSize.DeletedWeightOf(Text(now)) < ReviewSize.DeletedWeightOf(Text(was)),
                _ => true,
            };
            if (lower)
                lowered.Add($"lowering the gate {path} ({Show(was)} -> {Show(now)})");
        }
        lowered.AddRange(LoosenedReplyBars(before, after));
        return lowered;
    }

    /// <summary>
    /// GitHub #388: the reply bars <paramref name="after"/> lowers: the score any outcome needs, the classifier turned off, or the judge below
    /// the bar taken away or swapped (a judge that never answers leaves every low answer standing).
    /// </summary>
    private static IEnumerable<string> LoosenedReplyBars(JsonObject before, JsonObject after)
    {
        const string root = "replyIntent";
        const string byOutcome = $"{root}.minConfidenceByOutcome";
        var (was, now) = (Bars(before), Bars(after));
        if (was.All is null && was.Own.Count == 0)
            yield break;
        if (Flag(At(after, $"{root}.enabled")) == false && Flag(At(before, $"{root}.enabled")) != false)
            yield return $"turning off the gate {root}.minConfidence ({root}.enabled false)";
        if (Text(At(before, $"{root}.judge.chain")) is { } judge && Text(At(after, $"{root}.judge.chain")) is var other && other != judge)
            yield return $"changing who decides below the gate {root}.minConfidence ({root}.judge.chain {judge} -> {other ?? "unset"})";
        if (was.All is { } bar && (now.All is not { } left || left < bar))
            yield return $"lowering the gate {root}.minConfidence ({Show(At(before, $"{root}.minConfidence"))} -> {Show(At(after, $"{root}.minConfidence"))})";
        foreach (var name in was.Own.Keys.Union(now.Own.Keys, StringComparer.OrdinalIgnoreCase))
        {
            // An outcome with no bar of its own has the general one.
            double? had = was.Own.TryGetValue(name, out var own) ? own : was.All, has = now.Own.TryGetValue(name, out var next) ? next : now.All;
            if (had is { } needed && (has is not { } needs || needs < needed))
                yield return FormattableString.Invariant($"lowering the gate {byOutcome}.{name} ({needed} -> {(has is { } n ? n.ToString(CultureInfo.InvariantCulture) : "unset")})");
        }

        static (double? All, Dictionary<string, double> Own) Bars(JsonObject tree) => (Number(At(tree, $"{root}.minConfidence")),
            (At(tree, byOutcome) as JsonObject ?? []).Where(p => Number(p.Value) is not null).GroupBy(p => p.Key.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => Number(g.First().Value)!.Value, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// GitHub #299: <c>waitForChecks</c> from least to most waiting: off, watch (GitHub #337: approves while the checks run), required (also
    /// unset), all.
    /// </summary>
    private static int ChecksModeRank(JsonNode? node) =>
        (node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>().ToLowerInvariant() : null) switch
        {
            "off" => 0,
            "watch" => 1,
            "all" => 3,
            _ => 2,
        };

    /// <summary>GitHub #218: the order of a <c>deck.generation</c> or <c>deck.kinds.*</c> value; -1 for any other path or value.</summary>
    private static int DeckRank(string path, JsonNode? node) =>
        path.StartsWith("deck.", StringComparison.Ordinal) && node is JsonValue value && value.GetValueKind() == JsonValueKind.String
            ? ReviewDeckGenerationMode.Rank(value.GetValue<string>())
            : -1;

    /// <summary>
    /// A severity's rank, nit &lt; minor &lt; major &lt; blocker; GitHub #249: <c>none</c> (<c>approval.blockAtLeast</c>: nothing blocks) ranks above
    /// blocker, so a guard's <c>MaxSeverity</c> caps it and moving to it lowers the gate. -1 for anything else.
    /// </summary>
    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    private static int SeverityRank(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? ReviewRiskTiers.ApprovalBarRank(value.GetValue<string>()) : -1;

    private static JsonNode? At(JsonObject tree, string path)
    {
        JsonNode? node = tree;
        foreach (var part in path.Split('.'))
            node = node is JsonObject o ? o[part] : null;
        return node;
    }

    /// <summary>Whether <paramref name="tree"/> sets the dotted <paramref name="path"/> (to any value, null included).</summary>
    private static bool Has(JsonObject tree, string path)
    {
        var parts = path.Split('.');
        JsonNode? node = tree;
        for (var i = 0; i < parts.Length - 1; i++)
            node = node is JsonObject o ? o[parts[i]] : null;
        return node is JsonObject parent && parent.ContainsKey(parts[^1]);
    }

    private static List<string> Segments(string path)
    {
        var segments = new List<string>();
        var current = new StringBuilder();
        for (var i = 0; i < path.Length; i++)
        {
            var c = path[i];
            if (c == '.')
            {
                Flush();
                continue;
            }

            if (c == '[')
            {
                Flush();
                var end = path.IndexOf(']', i);
                end = end < 0 ? path.Length - 1 : end;
                segments.Add(path[i..(end + 1)]);
                i = end;
                continue;
            }
            current.Append(c);
        }
        Flush();
        return segments;

        void Flush()
        {
            if (current.Length > 0)
                segments.Add(current.ToString().Trim());
            current.Clear();
        }
    }

    private static bool Matches(List<string> pattern, List<string> path) =>
        pattern.Count > 0 && pattern.Count <= path.Count && pattern.Select((segment, i) => segment == path[i]
            || segment == "*" && !path[i].StartsWith('[')
            || segment == "[*]" && path[i].StartsWith('[')).All(match => match);

    private static double? Number(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.Number
            ? double.Parse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture) : null;

    private static bool? Flag(JsonNode? node) => node?.GetValueKind() switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };

    private static string Show(JsonNode? node) => node is null ? "unset" : node.ToJsonString();

    private static IEnumerable<string> Problems(ReviewPolicySettings settings) =>
        ReviewPolicySettingsValidator.Problems(settings).Concat(ValueProblems(settings));

    private static readonly NullabilityInfoContext Nullability = new();

    private static readonly IReadOnlyList<PropertyInfo> RequiredStrings = typeof(ReviewPolicySettings).GetProperties()
        .Where(p => p.PropertyType == typeof(string) && p.CanWrite && Nullability.Create(p).WriteState == NullabilityState.NotNull).ToList();

    /// <summary>GitHub #160: values the startup validator leaves to the binder but a layer can get wrong.</summary>
    private static IEnumerable<string> ValueProblems(ReviewPolicySettings settings)
    {
        foreach (var property in RequiredStrings.Where(p => p.GetValue(settings) is null))
            yield return $"{JsonNamingPolicy.CamelCase.ConvertName(property.Name)} cannot be null.";

        foreach (var row in settings.Post ?? [])
        {
            if (!Severities.Contains(row.MinSeverity))
                yield return $"post round {row.Round}: minSeverity '{row.MinSeverity}' is not {string.Join(", ", Severities)}.";
            if (double.IsNaN(row.MinConfidence) || row.MinConfidence is < 0 or > 1)
                yield return $"post round {row.Round}: minConfidence must be between 0 and 1.";
            if (row.Round < 1)
                yield return "post rows need a round of 1 or more.";
        }

        if (settings.Approval?.BlockAtLeast is { } block && !ReviewRiskTiers.ApprovalBars.Contains(block))
            yield return $"approval.blockAtLeast '{block}' is not {string.Join(", ", ReviewRiskTiers.ApprovalBars)}.";
        if (settings.Approval?.BlockMinConfidence is { } confidence && (double.IsNaN(confidence) || confidence is < 0 or > 1))
            yield return "approval.blockMinConfidence must be between 0 and 1.";
        foreach (var (name, value) in new[] { ("selectThreshold", settings.SelectThreshold), ("verifyDropBelow", settings.VerifyDropBelow),
                     ("baseDriftAffectedThreshold", settings.BaseDriftAffectedThreshold) })
        {
            if (double.IsNaN(value) || value is < 0 or > 1)
                yield return $"{name} must be between 0 and 1.";
        }

        if (settings.ProxyAnchor is not ("off" or "same-file" or "any-file"))
            yield return $"proxyAnchor '{settings.ProxyAnchor}' is not off, same-file or any-file.";
        if (settings.ProxyAnchorPicker is not ("rules" or "model"))
            yield return $"proxyAnchorPicker '{settings.ProxyAnchorPicker}' is not rules or model.";
        if (settings.ExternalTwin is not ("drop" or "reply"))
            yield return $"externalTwin '{settings.ExternalTwin}' is not drop or reply.";
        if (settings.MergeMethod is not ("rebase" or "squash" or "merge"))
            yield return $"mergeMethod '{settings.MergeMethod}' is not rebase, squash or merge.";
    }

    // ---- YAML ----

    /// <summary>A YAML node as JSON: plain scalars become booleans, numbers or null where they read as one.</summary>
    public static JsonNode? FromYaml(YamlNode node) => node switch
    {
        YamlMappingNode mapping => ObjectOf(mapping),
        YamlSequenceNode sequence => new JsonArray(sequence.Children.Select(FromYaml).ToArray()),
        YamlScalarNode scalar => ScalarOf(scalar),
        _ => throw new FormatException("The policy holds an unsupported YAML node."),
    };

    private static JsonObject ObjectOf(YamlMappingNode mapping)
    {
        var result = new JsonObject();
        foreach (var (key, value) in mapping.Children)
        {
            var name = key is YamlScalarNode { Value: { Length: > 0 } text } ? text : throw new FormatException("A policy key must be a scalar.");
            if (result.ContainsKey(name))
                throw new FormatException($"The policy repeats the key {name}.");
            result[name] = FromYaml(value);
        }
        return result;
    }

    private static JsonNode? ScalarOf(YamlScalarNode scalar)
    {
        var text = scalar.Value ?? "";
        if (scalar.Style is ScalarStyle.Plain or ScalarStyle.Any)
        {
            if (text is "" or "~" or "null" or "Null" or "NULL")
                return null;
            if (text is "true" or "True" or "TRUE")
                return JsonValue.Create(true);
            if (text is "false" or "False" or "FALSE")
                return JsonValue.Create(false);
            if (long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var whole))
                return JsonValue.Create(whole);
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var real) && double.IsFinite(real))
                return JsonValue.Create(real);
        }
        return JsonValue.Create(text);
    }
}
