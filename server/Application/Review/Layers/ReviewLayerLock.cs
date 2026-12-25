using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Antiphon.Server.Application.Review.Layers;

/// <summary>
/// GitHub #177: what one override in a layer's bundle was written against, as its <c>sources.lock</c> records it: the upstream layer
/// (<see cref="BaseLayer"/>), the hash of the whole upstream unit it overrides (<see cref="BaseHash"/>: the prompt document, the
/// workflow graph, the patched checks, the parent's keyed file, the copied check or template) and the hash of every part it touches
/// (<see cref="Parts"/>: the prompt anchors it patches, the workflow nodes its overlay names, the checks and fields its
/// <c>checks.patch.yaml</c> changes, the keys its <c>policy.yaml</c> or <c>models.yaml</c> sets, the check id or template path a whole
/// copy replaces), plus the hash of the result Antiphon merged (<see cref="ResolvedHash"/>).
/// </summary>
/// <remarks>
/// CARD-2338 S3: a keyed part the parent did not have when the layer was locked is recorded as <see cref="Absent"/>, so a parent that adds
/// it later is touched drift, while a part the lock does not name at all (an older lock) is unlocked: only the parent at the historical
/// commit may fill it, never the parent now.
/// </remarks>
public sealed record ReviewLockItem(string Kind)
{
    public const string PromptKind = "prompt";
    public const string WorkflowKind = "workflow";
    public const string ChecksKind = "checks";

    /// <summary>CARD-2338 S3: <c>policy.yaml</c> and <c>models.yaml</c>, locked per key.</summary>
    public const string KeyedKind = "keyed";

    /// <summary>CARD-2338 S3: a whole copy of a parent check (by check id) or template (by path), locked by its whole content.</summary>
    public const string CopyKind = "copy";

    /// <summary>CARD-2338 S3: the recorded hash of a keyed part the parent did not have.</summary>
    public const string Absent = "absent";

    /// <summary>The prompt a patch file names (<c>reviewer</c>, <c>check:&lt;id&gt;</c>, ...); null for the other kinds.</summary>
    public string? Patches { get; init; }

    public string? BaseLayer { get; init; }

    public string? BaseHash { get; init; }

    public IReadOnlyDictionary<string, string> Parts { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    public string? ResolvedHash { get; init; }

    /// <summary>
    /// The kind of the item a bundle file is: its workflow overlay, its checks patch, a keyed file, a whole copy of a parent check or template,
    /// or an anchored prompt patch (or a whole deck prompt file).
    /// </summary>
    public static string KindOf(string path) => path == ReviewBundleLayout.WorkflowFile ? WorkflowKind
        : path == ReviewBundleLayout.ChecksPatchFile ? ChecksKind
        : path is ReviewBundleLayout.PolicyFile or ReviewBundleLayout.ModelsFile ? KeyedKind
        : ReviewLayerMergeInputs.IsCopy(path) ? CopyKind
        : PromptKind;

    /// <summary>The locked hash of one part (a check id is matched case-insensitively, as the catalogue matches ids).</summary>
    public string? Part(string name) => Parts.TryGetValue(name, out var hash) ? hash
        : Kind is ChecksKind or CopyKind ? Parts.FirstOrDefault(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase)).Value
        : null;

    internal string PartsKey => Kind switch { WorkflowKind => "nodes", ChecksKind => "checks", KeyedKind => "keys", CopyKind => "copies", _ => "anchors" };

    internal string HashKey => Kind == WorkflowKind ? "graphHash" : "hash";
}

/// <summary>CARD-2338 S4: where a repo-root <c>sources.lock</c> was exported from: the repo and its exact base commit (not an upstream pin).</summary>
public sealed record ReviewLockGenerated(string? Repo, string? Base);

/// <summary>GitHub #174/#177: one merge recorded in <c>sources.lock</c>: the parent moved from one commit to another, how and who approved it.</summary>
public sealed record ReviewLockMerge(string? Parent, string? From, string? To, string? Method, string? Model, double? Confidence, string? ApprovedBy);

/// <summary>
/// GitHub #177: a bundle's <c>sources.lock</c>, written by Antiphon (the re-merge proposal, or the lock the layers report proposes for a
/// bundle with none) and never by hand:
/// <code>
/// parents:
///   system: { version: &lt;antiphon commit&gt; }
///   org:    { repo: org/review-config, path: "company", ref: main, sha: &lt;commit&gt; }
/// items:
///   prompts/reviewer.patch.md:
///     patches: reviewer
///     base: { layer: org, hash: &lt;h&gt;, anchors: { do-not-flag: &lt;h&gt;, severity-rubric: &lt;h&gt; } }
///     resolvedHash: &lt;h&gt;
///   workflow.yaml:
///     base: { layer: org, graphHash: &lt;h&gt;, nodes: { review: &lt;h&gt;, verify: &lt;h&gt; } }
///   checks.patch.yaml:
///     base: { layer: org, hash: &lt;h&gt;, checks: { "security/sql-injection": &lt;h&gt; } }
///   policy.yaml:
///     base: { layer: org, hash: &lt;h&gt;, keys: { approval.blockMinConfidence: &lt;h&gt;, "\"skip.paths\"": absent } }
///   models.yaml:
///     base: { layer: org, hash: &lt;h&gt;, keys: { reviewerCounts.deep: &lt;h&gt;, "paths.\"src/**\"": &lt;h&gt;, tiers.audit: &lt;h&gt; } }
///   checks/sql.md:
///     base: { layer: org, hash: &lt;h&gt;, copies: { SEC-0001: &lt;h&gt; } }
/// merges:
///   - { parent: org, from: &lt;sha&gt;, to: &lt;sha&gt;, method: agent, model: "...", confidence: 0.92, approvedBy: "auto" }
/// texts:
///   &lt;h&gt;: "the upstream text of a touched part, as last merged"
/// </code>
/// <c>texts</c> holds, by hash, the upstream text of each touched anchor section, workflow node, keyed value (canonical JSON) and copied
/// check or template as the layer was last merged onto it, so a run keeps the last merged result while an upstream change to a touched
/// part waits for a re-merge (GitHub #177 point 4). CARD-2338 S3: a keyed part id joins its YAML keys with dots and writes a key that is
/// not a plain name (a dot, a glob) as a JSON string, so a literal <c>"a.b"</c> key and a nested <c>a: { b }</c> never share an id.
/// GitHub #176's <c>anchors</c> map (<c>"reviewer#do-not-flag": &lt;h&gt;</c>) is still read for locks written before the items.
/// </summary>
public sealed partial record ReviewLayerLock(
    IReadOnlyDictionary<string, ReviewBundlePin> Parents,
    IReadOnlyDictionary<string, ReviewLockItem> Items,
    IReadOnlyList<ReviewLockMerge> Merges,
    IReadOnlyDictionary<string, string> Anchors,
    IReadOnlyDictionary<string, string> Texts)
{
    /// <summary>The parent that stands for Antiphon's own defaults (the built-in brief, the default workflow, the seed checks).</summary>
    public const string SystemParent = "system";

    public static readonly ReviewLayerLock Empty = new(new Dictionary<string, ReviewBundlePin>(), new Dictionary<string, ReviewLockItem>(), [],
        new Dictionary<string, string>(), new Dictionary<string, string>());

    public bool IsEmpty => Parents.Count == 0 && Items.Count == 0 && Anchors.Count == 0 && Merges.Count == 0;

    /// <summary>
    /// CARD-2338 S4: the repo-root lock's context (<see cref="ContextOf"/>): the ordered upstream bundles it was written against, by identity
    /// and never by commit. A run whose layers differ (another team, other or reordered facets) reads the lock as no lock at all.
    /// </summary>
    public string? Context { get; init; }

    /// <summary>CARD-2338 S4: the repo and exact base commit a repo-root lock was exported for. Metadata only: never an upstream pin.</summary>
    public ReviewLockGenerated? Generated { get; init; }

    /// <summary>
    /// CARD-2338 S4: the identity of the ordered layers below a repo root (org, team, facets, as a run stamps them): kind, name, host, repo and
    /// folder of each, in order. A commit change keeps it; another team, another facet or a reordering changes it.
    /// </summary>
    public static string ContextOf(IEnumerable<ReviewConfigBundleEntry> lower) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
        Encoding.UTF8.GetBytes(string.Join("\n", lower.Where(e => ReviewLayerKinds.AboveRepo(e.Kind))
            .Select(e => $"{e.Kind}|{e.Name}|{e.Host}|{e.Repo}|{ReviewBundleLayout.Root(e.Path)}")))));

    /// <summary>The Antiphon version the layer was last merged against (<c>parents.system.version</c>), or null.</summary>
    public string? SystemVersion => Parents.TryGetValue(SystemParent, out var system) ? system.Version : null;

    public ReviewLockItem? Item(string path) => Items.TryGetValue(path, out var item) ? item : null;

    /// <summary>The last merged upstream text recorded for <paramref name="hash"/>, or null.</summary>
    public string? Text(string? hash) => hash is not null && Texts.TryGetValue(hash, out var text) ? text : null;

    /// <summary>The GitHub #176 per-anchor hash (<c>anchors: { "&lt;prompt&gt;#&lt;anchor&gt;": &lt;h&gt; }</c>), or null.</summary>
    public string? AnchorHash(string target, string anchor) => Anchors.TryGetValue($"{target}#{anchor}", out var hash) ? hash : null;

    /// <summary>The lock in <paramref name="text"/>; an empty or unreadable lock records nothing.</summary>
    public static ReviewLayerLock Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return Empty;
        try
        {
            if (ReviewBundleYaml.Root(text) is not { } root)
                return Empty;
            var items = new Dictionary<string, ReviewLockItem>(StringComparer.Ordinal);
            if (ReviewBundleYaml.Child(root, "items") is YamlMappingNode itemMap)
            {
                foreach (var (key, value) in itemMap.Children)
                {
                    if (key is not YamlScalarNode { Value: { Length: > 0 } path } || value is not YamlMappingNode body)
                        continue;
                    var item = new ReviewLockItem(ReviewLockItem.KindOf(path.Trim())) { Patches = ReviewBundleYaml.Scalar(body, "patches"),
                        ResolvedHash = Hash(ReviewBundleYaml.Scalar(body, "resolvedHash")) };
                    if (ReviewBundleYaml.Child(body, "base") is YamlMappingNode baseNode)
                        item = item with
                        {
                            BaseLayer = ReviewBundleYaml.Scalar(baseNode, "layer"),
                            BaseHash = Hash(ReviewBundleYaml.Scalar(baseNode, item.HashKey)),
                            Parts = Map(ReviewBundleYaml.Child(baseNode, item.PartsKey), lower: true),
                        };
                    items[path.Trim()] = item;
                }
            }

            var merges = new List<ReviewLockMerge>();
            if (ReviewBundleYaml.Child(root, "merges") is YamlSequenceNode mergeList)
            {
                foreach (var merge in mergeList.Children.OfType<YamlMappingNode>())
                    merges.Add(new ReviewLockMerge(ReviewBundleYaml.Scalar(merge, "parent"), ReviewBundleYaml.Scalar(merge, "from"),
                        ReviewBundleYaml.Scalar(merge, "to"), ReviewBundleYaml.Scalar(merge, "method"), ReviewBundleYaml.Scalar(merge, "model"),
                        double.TryParse(ReviewBundleYaml.Scalar(merge, "confidence"), NumberStyles.Float, CultureInfo.InvariantCulture, out var c) ? c : null,
                        ReviewBundleYaml.Scalar(merge, "approvedBy")));
            }

            var texts = new Dictionary<string, string>(StringComparer.Ordinal);
            if (ReviewBundleYaml.Child(root, "texts") is YamlMappingNode textMap)
            {
                foreach (var (key, value) in textMap.Children)
                {
                    if (key is YamlScalarNode { Value: { Length: > 0 } hash } && value is YamlScalarNode { Value: { } body })
                        texts[hash.Trim().ToLowerInvariant()] = body;
                }
            }

            var generated = ReviewBundleYaml.Child(root, "generated") as YamlMappingNode;
            return new ReviewLayerLock(ReviewBundleYaml.Pins(ReviewBundleYaml.Child(root, "parents")), items, merges,
                Map(ReviewBundleYaml.Child(root, "anchors"), lower: true), texts)
            {
                Context = Hash(ReviewBundleYaml.Scalar(root, "context")),
                Generated = generated is null ? null
                    : new ReviewLockGenerated(ReviewBundleYaml.Scalar(generated, "repo"), ReviewBundleYaml.Scalar(generated, "base")),
            };
        }
        catch (Exception ex) when (ex is YamlException or FormatException)
        {
            return Empty;
        }
    }

    /// <summary>The lock as Antiphon writes it (see the type's summary); parents, items and texts in ordinal order, merges in order.</summary>
    public string Write()
    {
        var text = new StringBuilder().AppendLine("# Written by Antiphon (GitHub #174, #177); do not edit by hand.");
        if (Generated is { } generated)
        {
            text.Append("# Generated for ").Append(generated.Repo).Append(" at base ").Append(generated.Base)
                .AppendLine(": save it as .antiphon/review/sources.lock and commit it through the repo's usual review.");
            var fields = new List<string>();
            if (generated.Repo is { Length: > 0 } repo) fields.Add($"repo: {Scalar(repo)}");
            if (generated.Base is { Length: > 0 } baseSha) fields.Add($"base: {Scalar(baseSha)}");
            text.Append("generated: { ").Append(string.Join(", ", fields)).AppendLine(" }");
        }

        if (Context is { Length: > 0 } context)
            text.Append("context: ").AppendLine(context);
        if (Parents.Count > 0)
        {
            text.AppendLine("parents:");
            foreach (var (name, pin) in Parents.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                var fields = new List<string>();
                if (pin.Repo is { Length: > 0 } repo) fields.Add($" repo: {Scalar(repo)}");
                if (pin.Path is { } path) fields.Add($" path: {Quoted(path)}");
                if (pin.Ref is { Length: > 0 } reference) fields.Add($" ref: {Scalar(reference)}");
                if (pin.Sha is { Length: > 0 } sha) fields.Add($" sha: {Scalar(sha)}");
                if (pin.Version is { Length: > 0 } version) fields.Add($" version: {Scalar(version)}");
                text.Append("  ").Append(Scalar(name)).Append(": {").Append(string.Join(",", fields)).AppendLine(" }");
            }
        }

        if (Items.Count > 0)
        {
            text.AppendLine("items:");
            foreach (var (path, item) in Items.OrderBy(i => i.Key, StringComparer.Ordinal))
            {
                text.Append("  ").Append(Scalar(path)).AppendLine(":");
                if (item.Patches is { Length: > 0 } patches)
                    text.Append("    patches: ").AppendLine(Scalar(patches));
                var parts = string.Join(", ", item.Parts.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{Scalar(p.Key)}: {p.Value}"));
                text.Append("    base: { ");
                if (item.BaseLayer is { Length: > 0 } layer)
                    text.Append("layer: ").Append(Scalar(layer)).Append(", ");
                if (item.BaseHash is { Length: > 0 } baseHash)
                    text.Append(item.HashKey).Append(": ").Append(baseHash).Append(", ");
                text.Append(item.PartsKey).Append(": { ").Append(parts).AppendLine(" } }");
                if (item.ResolvedHash is { Length: > 0 } resolved)
                    text.Append("    resolvedHash: ").AppendLine(resolved);
            }
        }

        if (Merges.Count > 0)
        {
            text.AppendLine("merges:");
            foreach (var merge in Merges)
            {
                var fields = new List<string>();
                if (merge.Parent is { } parent) fields.Add($"parent: {Scalar(parent)}");
                if (merge.From is { } from) fields.Add($"from: {Scalar(from)}");
                if (merge.To is { } to) fields.Add($"to: {Scalar(to)}");
                if (merge.Method is { } method) fields.Add($"method: {Scalar(method)}");
                if (merge.Model is { } model) fields.Add($"model: {Quoted(model)}");
                if (merge.Confidence is { } confidence) fields.Add($"confidence: {confidence.ToString("0.00", CultureInfo.InvariantCulture)}");
                if (merge.ApprovedBy is { } approvedBy) fields.Add($"approvedBy: {Quoted(approvedBy)}");
                text.Append("  - { ").Append(string.Join(", ", fields)).AppendLine(" }");
            }
        }

        if (Anchors.Count > 0)
        {
            text.AppendLine("anchors:");
            foreach (var (anchor, hash) in Anchors.OrderBy(a => a.Key, StringComparer.Ordinal))
                text.Append("  ").Append(Quoted(anchor)).Append(": ").AppendLine(hash);
        }

        if (Texts.Count > 0)
        {
            text.AppendLine("texts:");
            foreach (var (hash, body) in Texts.OrderBy(t => t.Key, StringComparer.Ordinal))
                text.Append("  ").Append(hash).Append(": ").AppendLine(Quoted(body));
        }

        return text.ToString();
    }

    private static readonly JsonSerializerOptions QuoteJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._/@+-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex PlainScalar();

    /// <summary>A YAML double-quoted string: JSON escapes are YAML escapes.</summary>
    private static string Quoted(string value) => JsonSerializer.Serialize(value, QuoteJson);

    /// <summary>A name, sha or ref as a plain YAML scalar when it is one, else quoted.</summary>
    private static string Scalar(string value) => PlainScalar().IsMatch(value) ? value : Quoted(value);

    private static string? Hash(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToLowerInvariant();

    private static IReadOnlyDictionary<string, string> Map(YamlNode? node, bool lower)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (node is not YamlMappingNode mapping)
            return map;
        foreach (var (key, value) in mapping.Children)
        {
            if (key is YamlScalarNode { Value: { Length: > 0 } name } && value is YamlScalarNode { Value: { Length: > 0 } hash })
                map[name.Trim()] = lower ? hash.Trim().ToLowerInvariant() : hash.Trim();
        }

        return map;
    }
}
