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
    bool MayLowerGates = true, string? Detail = null);

/// <summary>GitHub #160: one effective policy value and the layer it came from (<c>default</c>, <c>instance</c>, <c>org</c>, <c>team</c>, <c>graph</c>, <c>repo</c>, <c>run</c>).</summary>
public sealed record ReviewPolicyValue(string Path, JsonNode? Value, string Source, string? Detail = null);

/// <summary>GitHub #160: one value that differs between two policy trees (a revision diff).</summary>
public sealed record ReviewPolicyDiffEntry(string Path, JsonNode? Before, JsonNode? After);

/// <summary>GitHub #160: a layer considered for a policy, its stored revision, and whether it was applied.</summary>
public sealed record ReviewPolicyAppliedLayer(string Layer, string Key, int? Revision, bool Applied, string? Detail = null, string? Note = null);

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

    /// <summary>The stored layer scopes, narrowest last.</summary>
    public static readonly IReadOnlyList<string> StoredScopes = [OrgLayer, TeamLayer, GraphLayer];

    /// <summary>Keys only the instance sets: the credential profile is chosen at intake by its own rules (GitHub #157).</summary>
    public static readonly IReadOnlyList<string> InstanceOnlyKeys = ["credentialProfile"];

    private static readonly IReadOnlyDictionary<string, string> ListKeys = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["post"] = "round",
        ["simpleChange"] = "id",
        ["shippedSources"] = "sourceRepo",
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
        if (settings.FileConventions is { } conventions)
            conventions.RuleSeverities = IgnoreCase(conventions.RuleSeverities);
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
        var sources = new Dictionary<string, (string Source, string? Detail)>(StringComparer.Ordinal);
        foreach (var (path, value) in instanceValues)
        {
            sources[path] = defaultValues.TryGetValue(path, out var builtIn) && JsonNode.DeepEquals(builtIn, value)
                ? (DefaultLayer, null)
                : (InstanceLayer, plainValues.TryGetValue(path, out var plain) && JsonNode.DeepEquals(plain, value)
                    ? ReviewPolicySettings.SectionName : instanceSource == InstanceLayer ? ReviewPolicySettings.SectionName : instanceSource);
        }

        var applied = new List<ReviewPolicyAppliedLayer>
        {
            new(DefaultLayer, "built-in", null, true),
            new(InstanceLayer, instanceSource, null, true, instanceSource == InstanceLayer ? ReviewPolicySettings.SectionName : instanceSource),
        };
        var warnings = new List<string>();
        var current = instanceTree;
        var baseline = layers.Count == 0 ? [] : Problems(ToSettings(instanceTree)).ToHashSet(StringComparer.Ordinal);
        foreach (var layer in layers)
        {
            var label = layer.Detail ?? $"{layer.Layer} {layer.Key}";
            var policy = Reparse(layer.Policy);
            var problems = new List<string>();
            var forbidden = new List<string>();
            foreach (var key in InstanceOnlyKeys.Where(policy.ContainsKey))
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
            problems.AddRange(GuardProblems(instance.Guards ?? [], instanceValues, touched, label));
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
                sources[path] = (layer.Layer, label);
            applied.Add(new(layer.Layer, layer.Key, layer.Revision, true, layer.Detail));
        }

        var values = Leaves(current).Select(leaf => sources.TryGetValue(leaf.Path, out var source)
            ? new ReviewPolicyValue(leaf.Path, leaf.Value?.DeepClone(), source.Source, source.Detail)
            : new ReviewPolicyValue(leaf.Path, leaf.Value?.DeepClone(), DefaultLayer)).ToList();
        var upper = applied.Where(a => a.Applied && a.Layer is not (DefaultLayer or InstanceLayer)).Select(a => a.Detail ?? $"{a.Layer} {a.Key}").ToList();
        var label2 = upper.Count == 0 ? instanceSource : $"{instanceSource} + {string.Join(" + ", upper)}";
        return new ReviewResolvedPolicy(Hash(current), current, values, applied, warnings, label2);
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
        applied.Add(new(layer.Layer, layer.Key, layer.Revision, false, layer.Detail, "left out"));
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

    private static IEnumerable<string> GuardProblems(IReadOnlyList<ReviewPolicyGuard> guards, Dictionary<string, JsonNode?> instance,
        IReadOnlyList<(string Path, JsonNode? Value)> touched, string label)
    {
        for (var i = 0; i < guards.Count; i++)
        {
            var guard = guards[i];
            var pattern = Segments(guard.Path ?? "");
            var key = $"{ReviewPolicySettings.SectionName}:Guards:{i}";
            foreach (var (path, value) in touched)
            {
                if (!Matches(pattern, Segments(path)))
                    continue;
                instance.TryGetValue(path, out var before);
                if (guard.Locked && !JsonNode.DeepEquals(before, value))
                {
                    yield return $"{label}: {path} is locked by the instance ({key}) at {Show(before)}; {Show(value)} is refused.";
                    continue;
                }

                if (Number(value) is { } number)
                {
                    if (guard.Min is { } min && number < min)
                        yield return $"{label}: {path} = {Show(value)} is below the instance minimum {min.ToString(CultureInfo.InvariantCulture)} ({key}).";
                    if (guard.Max is { } max && number > max)
                        yield return $"{label}: {path} = {Show(value)} is above the instance maximum {max.ToString(CultureInfo.InvariantCulture)} ({key}).";
                    if (Number(before) is { } was && (guard.RaiseOnly && number < was || guard.LowerOnly && number > was))
                        yield return $"{label}: {path} may only be {(guard.RaiseOnly ? "raised" : "lowered")} from the instance value {Show(before)} ({key}); {Show(value)} is refused.";
                }
                else if (Flag(value) is { } flag && Flag(before) is { } wasSet
                         && (guard.RaiseOnly && wasSet && !flag || guard.LowerOnly && !wasSet && flag))
                {
                    yield return $"{label}: {path} may only be {(guard.RaiseOnly ? "raised" : "lowered")} from the instance value {Show(before)} ({key}).";
                }
                else if (value is JsonArray list && before is JsonArray prior)
                {
                    if (guard.RaiseOnly && prior.FirstOrDefault(item => !list.Any(x => JsonNode.DeepEquals(x, item))) is { } removed)
                        yield return $"{label}: {path} may only add to the instance list ({key}); removing {Show(removed)} is refused.";
                    if (guard.LowerOnly && list.FirstOrDefault(item => !prior.Any(x => JsonNode.DeepEquals(x, item))) is { } added)
                        yield return $"{label}: {path} may only remove from the instance list ({key}); adding {Show(added)} is refused.";
                }
            }
        }
    }

    private enum Loosen { Up, ListRemove, ListAdd, Severity, AnyChange, TurnOff, TurnOn }

    /// <summary>The approval and human gates, and which way a change lowers each.</summary>
    private static readonly (string Path, Loosen How)[] Gates =
    [
        ("humanRequiredCategories", Loosen.ListRemove),
        ("largeSizes", Loosen.ListRemove),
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
        ("simpleChange", Loosen.AnyChange),
        ("gatesOff", Loosen.AnyChange),
        ("authorMayDecideRepos", Loosen.ListAdd),
        ("noHuman", Loosen.AnyChange),
        ("fixVerify.trustAuthorFixed", Loosen.TurnOn),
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
                _ => true,
            };
            if (lower)
                lowered.Add($"lowering the gate {path} ({Show(was)} -> {Show(now)})");
        }
        return lowered;
    }

    private static int SeverityRank(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? Array.IndexOf(Severities, value.GetValue<string>()) : -1;

    private static JsonNode? At(JsonObject tree, string path)
    {
        JsonNode? node = tree;
        foreach (var part in path.Split('.'))
            node = node is JsonObject o ? o[part] : null;
        return node;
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

        if (settings.Approval?.BlockAtLeast is { } block && !Severities.Contains(block))
            yield return $"approval.blockAtLeast '{block}' is not {string.Join(", ", Severities)}.";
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
