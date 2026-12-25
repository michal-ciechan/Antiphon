using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Application.Review.Cache;

/// <summary>One component that differs between a lookup's manifest and an earlier one: <c>changed</c>, <c>added</c> or <c>removed</c>.</summary>
public sealed record ReviewModelCacheChange(string Name, string Change, string? From, string? To)
{
    public const string Changed = "changed";
    public const string Added = "added";
    public const string Removed = "removed";
}

/// <summary>GitHub #136: a cache key with the manifest of the components it was hashed from.</summary>
public sealed record ReviewModelCacheKeyed(string Key, string Kind, IReadOnlyList<ReviewModelCacheComponent> Manifest);

/// <summary>
/// GitHub #136: the key manifest. <see cref="Build"/> names every component of a key's material (the same JSON
/// <see cref="ReviewModelCacheKey.Hash"/> hashes) with its own short hash and a label; <see cref="Diff"/> compares two
/// manifests; <see cref="Describe"/> turns the differences into the one-line miss reason
/// (<c>miss: cli.version 2.1.327 → 2.1.330; pack.suffix changed; everything else equal</c>).
/// </summary>
public static class ReviewModelCacheManifest
{
    /// <summary>The hex characters of a component's SHA-256 kept in the manifest.</summary>
    public const int HashLength = 12;

    /// <summary>At most this many completion inputs are named one by one; the rest are one <c>input.(more)</c> component.</summary>
    public const int MaxNamedInputs = 16;

    /// <summary>At most this many differences are spelled out in a reason; the rest are counted.</summary>
    public const int MaxReasonChanges = 4;

    private const int MaxLabel = 160;
    private const int MaxListedItems = 8;

    /// <summary>The CLI argument-template fields that are one <c>cli.flags</c> component.</summary>
    private static readonly HashSet<string> CliIdentity = new(StringComparer.Ordinal) { "profile", "version", "tools" };

    /// <summary>
    /// Components whose label is only a size or count, never the value: prompt and request text, the reviewer brief
    /// and pack, completion inputs. A change to one is reported as <c>changed</c>, without a before and after.
    /// </summary>
    public static bool IsContent(string name) =>
        name.StartsWith("input.", StringComparison.Ordinal)
        || name.StartsWith("pack", StringComparison.Ordinal)
        || name is "request.state" or "request.questions" or "request.instructions" or "request.expect" or "request.inputs" or "request.brief";

    /// <summary>
    /// The manifest of <paramref name="material"/> (a <see cref="ReviewModelCacheKey"/> material document), sorted by
    /// name. Deterministic: the same material always gives the same manifest.
    /// </summary>
    public static IReadOnlyList<ReviewModelCacheComponent> Build(JsonObject material)
    {
        var components = new List<ReviewModelCacheComponent>();
        foreach (var (name, value) in material)
        {
            switch (value)
            {
                case JsonObject request when name == "request":
                    Request(request, components);
                    break;
                case JsonObject cli when name == "cli":
                    Cli(cli, components);
                    break;
                case JsonObject agent when name == "agent":
                    foreach (var (part, item) in agent)
                    {
                        if (part == "cli" && item is JsonObject agentCli)
                            Cli(agentCli, components);
                        else
                            components.Add(Component($"agent.{part}", item));
                    }
                    break;
                case JsonObject section:
                    foreach (var (part, item) in section)
                        components.Add(Component($"{name}.{part}", item));
                    break;
                default:
                    components.Add(Component(name, value));
                    break;
            }
        }

        return components.OrderBy(c => c.Name, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// The components of <paramref name="current"/> that differ from <paramref name="earlier"/>: changed (both have it,
    /// with another hash), added (only the current has it) and removed (only the earlier has it), in name order.
    /// </summary>
    public static IReadOnlyList<ReviewModelCacheChange> Diff(IReadOnlyList<ReviewModelCacheComponent> current, IReadOnlyList<ReviewModelCacheComponent> earlier)
    {
        var before = new Dictionary<string, ReviewModelCacheComponent>(StringComparer.Ordinal);
        foreach (var component in earlier)
            before.TryAdd(component.Name, component);
        var now = new Dictionary<string, ReviewModelCacheComponent>(StringComparer.Ordinal);
        foreach (var component in current)
            now.TryAdd(component.Name, component);

        var changes = new List<ReviewModelCacheChange>();
        foreach (var name in now.Keys.Union(before.Keys).Order(StringComparer.Ordinal))
        {
            now.TryGetValue(name, out var a);
            before.TryGetValue(name, out var b);
            if (a is null)
                changes.Add(new ReviewModelCacheChange(name, ReviewModelCacheChange.Removed, b!.Label, null));
            else if (b is null)
                changes.Add(new ReviewModelCacheChange(name, ReviewModelCacheChange.Added, null, a.Label));
            else if (!string.Equals(a.Hash, b.Hash, StringComparison.Ordinal))
                changes.Add(new ReviewModelCacheChange(name, ReviewModelCacheChange.Changed, b.Label, a.Label));
        }

        return changes;
    }

    /// <summary>
    /// The differences as a reason: <c>miss: cli.version 2.1.327 → 2.1.330; pack.suffix changed; everything else equal</c>.
    /// A setting shows its before and after; a text only that it changed. Past <see cref="MaxReasonChanges"/> the rest are counted.
    /// </summary>
    public static string Describe(IReadOnlyList<ReviewModelCacheChange> changes)
    {
        if (changes.Count == 0)
            return "miss: every component matches the nearest entry";
        var parts = changes.Take(MaxReasonChanges).Select(DescribeOne).ToList();
        if (changes.Count > MaxReasonChanges)
            parts.Add($"{changes.Count - MaxReasonChanges} more changed");
        parts.Add("everything else equal");
        return "miss: " + string.Join("; ", parts);
    }

    private static string DescribeOne(ReviewModelCacheChange change) => change.Change switch
    {
        ReviewModelCacheChange.Added => $"{change.Name} added",
        ReviewModelCacheChange.Removed => $"{change.Name} removed",
        _ when !IsContent(change.Name) && change.From is not null && change.To is not null && change.From != change.To
            => $"{change.Name} {change.From} → {change.To}",
        _ => $"{change.Name} changed",
    };

    /// <summary>The short hash of <paramref name="node"/>'s canonical JSON.</summary>
    public static string ShortHash(JsonNode? node) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ReviewModelCacheKey.Canonical(node))))[..HashLength].ToLowerInvariant();

    private static void Cli(JsonObject cli, List<ReviewModelCacheComponent> components)
    {
        components.Add(Component("cli.name", cli["profile"]));
        components.Add(Component("cli.version", cli["version"]));
        components.Add(Component("cli.tools", cli["tools"]));
        var flags = new JsonObject();
        foreach (var (name, value) in cli)
        {
            if (!CliIdentity.Contains(name))
                flags[name] = value?.DeepClone();
        }
        components.Add(Component("cli.flags", flags));
    }

    /// <summary>
    /// The request's sections. A reviewer pack splits at its group heading into <c>pack.prefix</c> (the shared context:
    /// diff, files, shipped changes) and <c>pack.suffix</c> (the group's checks, output contract and instructions); its
    /// hash field is the pack again and is left out. The brief is hashed with the pack taken out, so a pack change does
    /// not also read as a brief change. Each completion input is its own <c>input.&lt;name&gt;</c> component. GitHub #390: each assigned
    /// check's prompt hash is its own <c>check.&lt;id&gt;</c> component, so a miss names the check whose prompt changed.
    /// </summary>
    private static void Request(JsonObject request, List<ReviewModelCacheComponent> components)
    {
        var pack = request["pack"] is JsonValue packValue && packValue.TryGetValue<string>(out var packText) ? packText : null;
        var group = request["group"] is JsonValue groupValue && groupValue.TryGetValue<string>(out var groupText) ? groupText : null;
        var packHash = request["packHash"] is JsonValue hashValue && hashValue.TryGetValue<string>(out var hashText) ? hashText : null;
        foreach (var (name, value) in request)
        {
            switch (name)
            {
                case "packHash":
                    break;
                case "pack" when pack is not null:
                    var marker = group is null ? null : $"\n# Reviewer group: {group} (";
                    var split = marker is null ? -1 : pack.LastIndexOf(marker, StringComparison.Ordinal);
                    if (split >= 0)
                    {
                        components.Add(Text("pack.prefix", pack[..split]));
                        components.Add(Text("pack.suffix", pack[split..]));
                    }
                    else
                    {
                        components.Add(Text("pack", pack));
                    }
                    break;
                case "brief" when value is JsonValue brief && brief.TryGetValue<string>(out var briefText):
                    var template = BriefTemplate(briefText, pack, packHash);
                    components.Add(new ReviewModelCacheComponent("request.brief", ShortHash(JsonValue.Create(template)),
                        string.IsNullOrEmpty(pack) ? Chars(template) : $"{Chars(template)}, pack excluded"));
                    break;
                case "inputs" when value is JsonArray inputs:
                    Inputs(inputs, components);
                    break;
                case "checkHashes" when value is JsonObject checkHashes:
                    foreach (var (id, hash) in checkHashes)
                    {
                        var label = hash is JsonValue hashNode && hashNode.TryGetValue<string>(out var prompt) && prompt.Length > 0
                            ? prompt[..Math.Min(HashLength, prompt.Length)]
                            : "(no prompt hash)";
                        components.Add(new ReviewModelCacheComponent($"check.{id}", ShortHash(hash), label));
                    }
                    break;
                default:
                    components.Add(Component($"request.{name}", value));
                    break;
            }
        }
    }

    /// <summary>
    /// The brief without the pack it inlines (the brief carries the pack trimmed at the end, under a heading naming its
    /// hash prefix), so only the brief's own wording, checks and repository lines are left.
    /// </summary>
    private static string BriefTemplate(string brief, string? pack, string? packHash)
    {
        if (!string.IsNullOrEmpty(pack))
        {
            var inlined = pack.TrimEnd();
            if (inlined.Length > 0)
                brief = brief.Replace(inlined, "", StringComparison.Ordinal);
        }
        if (!string.IsNullOrEmpty(packHash))
            brief = brief.Replace(packHash[..Math.Min(12, packHash.Length)], "", StringComparison.Ordinal);
        return brief;
    }

    private static void Inputs(JsonArray inputs, List<ReviewModelCacheComponent> components)
    {
        if (inputs.Count == 0)
        {
            components.Add(Component("request.inputs", inputs));
            return;
        }

        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        var rest = new JsonArray();
        var restChars = 0;
        var named = 0;
        foreach (var input in inputs)
        {
            var body = input?["body"] is JsonValue b && b.TryGetValue<string>(out var text) ? text : "";
            if (named >= MaxNamedInputs)
            {
                rest.Add(input?.DeepClone());
                restChars += body.Length;
                continue;
            }

            var raw = input?["name"] is JsonValue n && n.TryGetValue<string>(out var inputName) && !string.IsNullOrWhiteSpace(inputName)
                ? inputName.Trim()
                : "unnamed";
            var count = seen[raw] = seen.GetValueOrDefault(raw) + 1;
            var name = count == 1 ? raw : $"{raw}#{count}";
            components.Add(new ReviewModelCacheComponent($"input.{Bound(name, 64)}", ShortHash(input), Chars(body)));
            named++;
        }

        if (rest.Count > 0)
            components.Add(new ReviewModelCacheComponent("input.(more)", ShortHash(rest), $"{rest.Count} inputs, {restChars.ToString("N0", CultureInfo.InvariantCulture)} chars"));
    }

    private static ReviewModelCacheComponent Text(string name, string text) =>
        new(name, ShortHash(JsonValue.Create(text)), Chars(text));

    private static ReviewModelCacheComponent Component(string name, JsonNode? value) => new(name, ShortHash(value), Label(name, value));

    private static string Chars(string text) => $"{text.Length.ToString("N0", CultureInfo.InvariantCulture)} chars";

    private static string? Label(string name, JsonNode? value)
    {
        if (value is null)
            return "(none)";
        if (IsContent(name))
        {
            return value switch
            {
                JsonValue v when v.TryGetValue<string>(out var text) => Chars(text),
                JsonArray array when name == "request.questions" => Questions(array),
                JsonArray array => $"{array.Count} items",
                _ => Chars(ReviewModelCacheKey.Canonical(value)),
            };
        }

        return Bound(name switch
        {
            "provider.endpoint" when value is JsonValue v && v.TryGetValue<string>(out var endpoint) => Endpoint(endpoint),
            "repository.commit" when value is JsonValue v && v.TryGetValue<string>(out var sha) => sha.Length > 12 ? sha[..12] : sha,
            _ => value switch
            {
                JsonArray array => List(array),
                JsonObject obj => string.Join(" ", obj.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={Scalar(p.Value)}")),
                _ => Scalar(value),
            },
        }, MaxLabel);
    }

    private static string Questions(JsonArray questions)
    {
        var names = questions.Select(q => q?["name"] is JsonValue n && n.TryGetValue<string>(out var name) ? name : null)
            .OfType<string>().ToList();
        var listed = string.Join(", ", names.Take(MaxListedItems));
        var more = names.Count > MaxListedItems ? $" +{names.Count - MaxListedItems} more" : "";
        return Bound($"{questions.Count} questions: {listed}{more}", MaxLabel);
    }

    private static string List(JsonArray array)
    {
        if (array.Count == 0)
            return "(none)";
        var listed = string.Join(", ", array.Take(MaxListedItems).Select(Scalar));
        return array.Count > MaxListedItems ? $"{listed} +{array.Count - MaxListedItems} more" : listed;
    }

    private static string Scalar(JsonNode? node) => node switch
    {
        null => "(none)",
        JsonValue v when v.TryGetValue<string>(out var text) => text,
        JsonValue v when v.TryGetValue<bool>(out var flag) => flag ? "true" : "false",
        JsonValue v => v.ToJsonString(),
        _ => ReviewModelCacheKey.Canonical(node),
    };

    /// <summary>An endpoint as scheme, host, port and path only: no user information, query or fragment.</summary>
    private static string Endpoint(string endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            ? $"{uri.Scheme}://{uri.Authority}{uri.AbsolutePath}"
            : "(not a URL)";

    private static string Bound(string value, int max)
    {
        if (value.Length <= max)
            return value;
        var length = char.IsHighSurrogate(value[max - 1]) ? max - 1 : max;
        return value[..length] + "…";
    }
}
