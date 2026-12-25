using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Deck;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Services;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Antiphon.Server.Application.Review.Layers;

/// <summary>
/// GitHub #177 point 2: the drift state of one override against the upstream it was locked to. <see cref="Current"/>: the upstream is
/// what the lock records. <see cref="DriftedClean"/>: the upstream changed only parts the override does not touch. <see cref="DriftedTouched"/>:
/// the upstream changed an anchor, node or check field the override changes. <see cref="Conflict"/>: an anchor, node or check the
/// override names is gone. <see cref="Unlocked"/>: no lock records what the override was written against (an override added since,
/// or a bundle Antiphon has not locked yet), so only a gone part can be told.
/// </summary>
public static class ReviewDriftStates
{
    public const string Current = "current";
    public const string DriftedClean = "drifted-clean";
    public const string DriftedTouched = "drifted-touched";
    public const string Conflict = "conflict";
    public const string Unlocked = "unlocked";

    public static readonly IReadOnlyList<string> All = [Current, DriftedClean, DriftedTouched, Conflict, Unlocked];

    public static int Rank(string? state) => state switch { Conflict => 4, DriftedTouched => 3, DriftedClean => 2, Unlocked => 1, _ => 0 };

    /// <summary>The worst of <paramref name="states"/> (<see cref="Current"/> for none).</summary>
    public static string Worst(IEnumerable<string> states) => states.DefaultIfEmpty(Current).MaxBy(Rank)!;

    /// <summary>A run flags these: it keeps the last merged result, or the last good one, and asks for a re-merge.</summary>
    public static bool Flags(string? state) => state is DriftedTouched or Conflict;

    /// <summary>What a run does about each state (GitHub #177 point 4).</summary>
    public const string Applied = "applied";
    public const string AppliedToNew = "applied to the new upstream";
    public const string KeptLastMerged = "kept the last merged result until a merge is accepted";
    public const string NoLastMerged = "applied to the new upstream: the lock records no last merged text for the touched parts";
    public const string LastGood = "left out: the run uses the last good result";
}

/// <summary>GitHub #177: one part an override touches (an anchor, a node, a check), its locked hash and its hash in the upstream now.</summary>
public sealed record ReviewLayerItemPart(string Name, string State, string? Locked, string? Now)
{
    public const string Same = "current";
    public const string Changed = "changed";
    public const string Gone = "gone";
    public const string New = "unlocked";

    public static ReviewLayerItemPart Of(string name, string? locked, string? now) =>
        new(name, now is null ? Gone : locked is null ? New : string.Equals(locked, now, StringComparison.OrdinalIgnoreCase) ? Same : Changed, locked, now);
}

/// <summary>
/// GitHub #177: the lock state of one override in one bundle: the bundle (<see cref="Layer"/>, its label), the file, its kind
/// (<c>prompt</c>, <c>workflow</c>, <c>checks</c>), the prompt it patches, its drift state, the upstream layer it is written against,
/// the locked and current hashes of the whole upstream unit and of each touched part, what the run did about it (<see cref="Action"/>;
/// null outside a run) and the watched upstream whose re-merge it requests (<see cref="ReMerge"/>).
/// </summary>
public sealed record ReviewLayerItemState(string Layer, string File, string Kind, string State)
{
    public string? Target { get; init; }
    public string? BaseLayer { get; init; }
    public string? LockedHash { get; init; }
    public string? Hash { get; init; }
    public IReadOnlyList<ReviewLayerItemPart> Parts { get; init; } = [];
    public string? Action { get; init; }
    public string? ReMerge { get; init; }

    [JsonIgnore]
    public string Key => $"{Layer}|{File}|{Target}";

    /// <summary><c>team acme/payments@0123456789ab: prompts/team.patch.md (reviewer): drifted-touched do-not-flag (kept ...)</c>.</summary>
    public string Describe()
    {
        var parts = Parts.Where(p => p.State is ReviewLayerItemPart.Changed or ReviewLayerItemPart.Gone).Select(p => $"{p.Name} {p.State}").ToList();
        return $"{Layer}: {File}{(Target is null ? "" : $" ({Target})")}: {State}{(parts.Count == 0 ? "" : $" [{string.Join(", ", parts)}]")}"
            + (Action is null ? "" : $" ({Action})") + (ReMerge is null ? "" : $"; re-merge requested on {ReMerge}");
    }
}

/// <summary>
/// GitHub #177: the drift of a layer's overrides, by hash comparison only: per prompt patch (its anchors), per workflow overlay (the
/// nodes it names) and per checks patch (the checks and fields it changes), against the upstream the run (or the layers report) reads.
/// </summary>
public static class ReviewLayerDrift
{
    /// <summary>The state of an item from its parts and the whole upstream unit's hashes.</summary>
    public static string StateOf(bool locked, IReadOnlyList<ReviewLayerItemPart> parts, string? lockedBase, string? baseNow)
    {
        if (parts.Any(p => p.State == ReviewLayerItemPart.Gone))
            return ReviewDriftStates.Conflict;
        if (!locked)
            return ReviewDriftStates.Unlocked;
        if (parts.Any(p => p.State == ReviewLayerItemPart.Changed))
            return ReviewDriftStates.DriftedTouched;
        return lockedBase is not null && baseNow is not null && !string.Equals(lockedBase, baseNow, StringComparison.OrdinalIgnoreCase)
            ? ReviewDriftStates.DriftedClean
            : ReviewDriftStates.Current;
    }

    /// <summary>The run's action for an item in <paramref name="state"/> that applied (or was left out for a reason of its own).</summary>
    public static string ActionOf(string state, bool kept = false) => state switch
    {
        ReviewDriftStates.Conflict => ReviewDriftStates.LastGood,
        ReviewDriftStates.DriftedTouched => kept ? ReviewDriftStates.KeptLastMerged : ReviewDriftStates.NoLastMerged,
        ReviewDriftStates.DriftedClean => ReviewDriftStates.AppliedToNew,
        _ => ReviewDriftStates.Applied,
    };

    /// <summary>The layer kind a base layer names (<c>org</c>, <c>org org@sha12</c>, <c>team acme/x@sha12</c>), or null for the system and the instance.</summary>
    public static string? ParentKind(string? baseLayer)
    {
        var first = (baseLayer ?? "").Trim().Split(' ', 2)[0];
        return ReviewLayerKinds.All.Contains(first) ? first : null;
    }

    public static string Sha(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    // ---- prompts ----

    /// <summary>The identity of a prompt document: its sections' anchors and upstream hashes, in order (patches leave both alone).</summary>
    public static string DocHash(ReviewPromptDocument doc) =>
        Sha(string.Join("\n", doc.Sections.Select(s => $"{s.Anchor}\u0001{s.UpstreamHash}")));

    /// <summary>A prompt patch's state against <paramref name="upstream"/> (the document its anchors live in; null when there is none).</summary>
    public static ReviewLayerItemState Prompt(string layer, ReviewPromptPatch patch, ReviewPromptDocument? upstream, string? upstreamLayer, ReviewLayerLock locks)
    {
        var item = locks.Item(patch.File);
        var parts = patch.Ops.Select(op => ReviewLayerItemPart.Of(op.Anchor, item?.Part(op.Anchor) ?? locks.AnchorHash(patch.Target, op.Anchor),
            upstream is not null && upstream.Find(op.Anchor) is >= 0 and var index ? upstream.Sections[index].UpstreamHash : null)).ToList();
        var hash = upstream is null ? null : DocHash(upstream);
        return new ReviewLayerItemState(layer, patch.File, ReviewLockItem.PromptKind,
            StateOf(item is not null || parts.Any(p => p.Locked is not null), parts, item?.BaseHash, hash))
        {
            Target = patch.Target, BaseLayer = upstreamLayer ?? item?.BaseLayer, LockedHash = item?.BaseHash, Hash = hash, Parts = parts,
        };
    }

    /// <summary>GitHub #220: a whole deck prompt file's state against the upstream document it replaces.</summary>
    public static ReviewLayerItemState DeckFile(string layer, string path, string target, ReviewPromptDocument? upstream, string? upstreamLayer, ReviewLayerLock locks)
    {
        var item = locks.Item(path);
        var parts = (upstream?.Sections.Where(s => s.Anchor is not null).Select(s => s.Anchor!) ?? [])
            .Select(anchor => ReviewLayerItemPart.Of(anchor, item?.Part(anchor),
                upstream is not null && upstream.Find(anchor) is >= 0 and var index ? upstream.Sections[index].UpstreamHash : null))
            .ToList();
        var hash = upstream is null ? null : DocHash(upstream);
        return new ReviewLayerItemState(layer, path, ReviewLockItem.PromptKind,
            StateOf(item is not null || parts.Any(p => p.Locked is not null), parts, item?.BaseHash, hash))
        {
            Target = target, BaseLayer = upstreamLayer ?? item?.BaseLayer, LockedHash = item?.BaseHash, Hash = hash, Parts = parts,
        };
    }

    /// <summary>
    /// The lock of a prompt patch against <paramref name="upstream"/>: the document's hash, each anchor's section hash and, except for the
    /// built-in brief (rendered per request), the section's text as last merged; and the hash of the prompt with the patch applied.
    /// </summary>
    public static ReviewLockItem PromptLock(ReviewPromptPatch patch, ReviewPromptDocument upstream, string baseLayer, IDictionary<string, string> texts)
    {
        var parts = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var op in patch.Ops)
        {
            if (upstream.Find(op.Anchor) is not (>= 0 and var index))
                continue;
            var section = upstream.Sections[index];
            parts[op.Anchor] = section.UpstreamHash;
            if (patch.Target != ReviewPromptTargets.ReviewerBrief)
                texts[section.UpstreamHash] = section.Text;
        }

        var resolution = new ReviewPromptResolution(patch.Target, ReviewPromptPatchSet.Of([patch]));
        resolution.Add(baseLayer, upstream.Clone());
        resolution.ApplyRemaining();
        return new ReviewLockItem(ReviewLockItem.PromptKind)
        {
            Patches = patch.Target, BaseLayer = baseLayer, BaseHash = DocHash(upstream), Parts = parts,
            ResolvedHash = resolution.Conflicted ? null : ReviewPromptAnchors.Hash(resolution.Documents[^1].Doc.Render()),
        };
    }

    // ---- workflow ----

    private static readonly string[] OverlayMarks = [ReviewWorkflowOverlay.OriginParam, ReviewWorkflowOverlay.LayerParam];

    private static IReadOnlyDictionary<string, object?> Unmarked(IReadOnlyDictionary<string, object?> parameters) =>
        parameters.Where(p => !OverlayMarks.Contains(p.Key)).OrderBy(p => p.Key, StringComparer.Ordinal).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);

    /// <summary>A node's hash: kind, run, description and params, without the overlay marks (which name the layer's commit).</summary>
    public static string NodeHash(WorkflowNode node) => Sha(JsonSerializer.Serialize(new
    {
        node.Id, kind = node.Kind.ToString(), node.Run, node.Description, @params = Unmarked(node.Params),
    }));

    /// <summary>A graph's hash without the overlay marks, so a lower layer's new commit alone is not an upstream change.</summary>
    public static string GraphHash(WorkflowDefinition graph) =>
        (graph with { Nodes = graph.Nodes.Select(n => n with { Params = Unmarked(n.Params) }).ToList() }).Hash();

    /// <summary>A node's definition as the lock keeps it (the stored graph's JSON shape).</summary>
    public static string NodeText(WorkflowNode node) =>
        JsonSerializer.Serialize(new WorkflowNodeDto(node.Id, node.Kind, node.Run, node.Description, Unmarked(node.Params)), ReviewWorkflowService.GraphJsonOptions);

    public static WorkflowNode? NodeFromText(string text)
    {
        try
        {
            return JsonSerializer.Deserialize<WorkflowNodeDto>(text, ReviewWorkflowService.GraphJsonOptions) is { Id.Length: > 0 } dto
                ? new WorkflowNode(dto.Id, dto.Kind, dto.Run, dto.Description,
                    (dto.Params ?? new Dictionary<string, object?>()).ToDictionary(p => p.Key, p => ReviewJsonValues.ToClr(p.Value), StringComparer.Ordinal))
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The upstream nodes an overlay names: those it removes, skips, replaces, overrides or sets a field of, the ends of the edges it
    /// inserts on or removes, and the upstream ends of the edges it adds. An overlay that does not read names none (it conflicts when applied).
    /// </summary>
    public static IReadOnlyList<string> TouchedNodes(string overlayYaml)
    {
        var touched = new List<string?>();
        try
        {
            var stream = SafeYaml.Load(overlayYaml);
            if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is not YamlMappingNode root)
                return [];
            foreach (var key in new[] { "remove", "skip" })
            {
                if (ReviewBundleYaml.Child(root, key) is YamlSequenceNode list)
                    touched.AddRange(list.Children.OfType<YamlScalarNode>().Select(s => s.Value));
            }

            foreach (var key in new[] { "replace", "override" })
            {
                if (ReviewBundleYaml.Child(root, key) is YamlMappingNode map)
                    touched.AddRange(map.Children.Keys.OfType<YamlScalarNode>().Select(s => s.Value));
            }

            if (ReviewBundleYaml.Child(root, "set") is YamlMappingNode set)
                touched.AddRange(set.Children.Keys.OfType<YamlScalarNode>().Select(s => s.Value is { } path && path.IndexOf('.') > 0 ? path[..path.IndexOf('.')] : null));
            if (ReviewBundleYaml.Child(root, "insert") is YamlSequenceNode inserts)
            {
                foreach (var item in inserts.Children.OfType<YamlMappingNode>())
                {
                    if (ReviewBundleYaml.Scalar(item, "between") is { } between)
                        Ends(new YamlScalarNode(between), null);
                }
            }

            if (ReviewBundleYaml.Child(root, "removeEdges") is YamlSequenceNode removed)
            {
                foreach (var item in removed.Children)
                    Ends(item, null);
            }

            if (ReviewBundleYaml.Child(root, "add") is YamlMappingNode add && ReviewBundleYaml.Child(add, "edges") is YamlSequenceNode edges)
            {
                var added = ReviewBundleYaml.Child(add, "nodes") is YamlMappingNode nodes
                    ? nodes.Children.Keys.OfType<YamlScalarNode>().Select(s => s.Value ?? "").ToHashSet(StringComparer.Ordinal)
                    : [];
                foreach (var item in edges.Children)
                    Ends(item, added);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // An overlay that does not read touches nothing here; applying it is the conflict.
        }

        return touched.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t!.Trim()).Distinct(StringComparer.Ordinal).ToList();

        void Ends(YamlNode item, HashSet<string>? skip)
        {
            foreach (var edge in ReviewWorkflowYaml.ParseEdgeItem(item))
            {
                if (skip?.Contains(edge.From) != true)
                    touched.Add(edge.From);
                if (skip?.Contains(edge.To) != true)
                    touched.Add(edge.To);
            }
        }
    }

    /// <summary>A workflow overlay's state against <paramref name="upstream"/>, the graph of the layers below it.</summary>
    public static ReviewLayerItemState Workflow(string layer, string overlayYaml, WorkflowDefinition upstream, ReviewLayerLock locks)
    {
        var item = locks.Item(ReviewBundleLayout.WorkflowFile);
        var parts = TouchedNodes(overlayYaml)
            .Select(id => ReviewLayerItemPart.Of(id, item?.Part(id), upstream.Node(id) is { } node ? NodeHash(node) : null)).ToList();
        var hash = GraphHash(upstream);
        return new ReviewLayerItemState(layer, ReviewBundleLayout.WorkflowFile, ReviewLockItem.WorkflowKind, StateOf(item is not null, parts, item?.BaseHash, hash))
        {
            BaseLayer = item?.BaseLayer, LockedHash = item?.BaseHash, Hash = hash, Parts = parts,
        };
    }

    /// <summary>
    /// GitHub #177 point 4: the graph a <c>drifted-touched</c> overlay applies to: <paramref name="upstream"/> with each changed node the
    /// overlay touches back at its definition as last merged (the lock's text); the nodes restored are named. Untouched nodes keep the new upstream.
    /// </summary>
    public static WorkflowDefinition LastMerged(WorkflowDefinition upstream, ReviewLayerItemState state, ReviewLayerLock locks, out IReadOnlyList<string> restored)
    {
        var nodes = upstream.Nodes.ToList();
        var names = new List<string>();
        foreach (var part in state.Parts.Where(p => p.State == ReviewLayerItemPart.Changed))
        {
            var index = nodes.FindIndex(n => n.Id == part.Name);
            if (index >= 0 && locks.Text(part.Locked) is { } text && NodeFromText(text) is { } node && node.Id == part.Name)
            {
                nodes[index] = node;
                names.Add(part.Name);
            }
        }

        restored = names;
        return names.Count == 0 ? upstream : upstream with { Nodes = nodes };
    }

    public static ReviewLockItem WorkflowLock(string overlayYaml, WorkflowDefinition upstream, string baseLayer, IDictionary<string, string> texts)
    {
        var parts = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var id in TouchedNodes(overlayYaml))
        {
            if (upstream.Node(id) is not { } node)
                continue;
            var hash = NodeHash(node);
            parts[id] = hash;
            texts[hash] = NodeText(node);
        }

        var result = ReviewWorkflowOverlay.Apply(upstream, overlayYaml, "lock");
        return new ReviewLockItem(ReviewLockItem.WorkflowKind)
        {
            BaseLayer = baseLayer, BaseHash = GraphHash(upstream), Parts = parts,
            ResolvedHash = result.Applied ? GraphHash(result.Effective!) : null,
        };
    }

    // ---- checks ----

    /// <summary>The checks a patch changes, each with the fields it sets (disabling sets <c>status</c>).</summary>
    public static IReadOnlyList<(string Id, IReadOnlyList<string> Fields)> PatchedChecks(ReviewChecksPatch patch)
    {
        var fields = new List<(string Id, string Field)>();
        fields.AddRange(patch.Disable.Select(id => (id, "status")));
        foreach (var (id, change) in patch.Change)
        {
            if (change.Severity is not null) fields.Add((id, "severity"));
            if (change.RequiresHuman is not null) fields.Add((id, "requiresHuman"));
            if (change.Status is not null) fields.Add((id, "status"));
            if (change.Model is not null) fields.Add((id, "model"));
            if (change.Triggers is not null) fields.Add((id, "triggers"));
        }

        return fields.GroupBy(f => f.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => (g.Key, (IReadOnlyList<string>)g.Select(f => f.Field).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList()))
            .ToList();
    }

    private static string Field(ReviewCheck check, string field) => field switch
    {
        "severity" => check.Severity.ToString(),
        "requiresHuman" => check.RequiresHuman ? "true" : "false",
        "status" => check.Status,
        "model" => check.Model is { } model ? $"{model.Kind} {model.Name} {model.Fallback}" : "",
        "triggers" => string.Join("|", new[] { check.Triggers.Globs, check.Triggers.Languages, check.Triggers.Tags, check.Triggers.Symbols }
            .Select(list => string.Join(";", list))),
        _ => "",
    };

    /// <summary>A check's hash: its definition and prompt hash, not where it was read from.</summary>
    public static string CheckHash(ReviewCheck check) => Sha(string.Join("\n", check.Id, check.Title, check.Category,
        Field(check, "severity"), Field(check, "requiresHuman"), Field(check, "status"), Field(check, "model"), Field(check, "triggers"), check.PromptHash));

    /// <summary>The hash of the fields a patch sets, as the upstream has them: what the patch overrides.</summary>
    public static string FieldsHash(ReviewCheck check, IReadOnlyList<string> fields) => Sha(string.Join("\n", fields.Select(f => $"{f}={Field(check, f)}")));

    /// <summary>GitHub #68: the fields a patch sets as the upstream has them, one <c>field: value</c> line each (a re-merge input).</summary>
    public static string FieldsText(ReviewCheck check, IReadOnlyList<string> fields) => string.Join("\n", fields.Select(f => $"{f}: {Field(check, f)}"));

    /// <summary>A checks patch's state against <paramref name="upstream"/>, the catalogue of the layers below it (by id, case-insensitive).</summary>
    public static ReviewLayerItemState Checks(string layer, ReviewChecksPatch patch, IReadOnlyDictionary<string, ReviewCheck> upstream, ReviewLayerLock locks)
    {
        var item = locks.Item(ReviewBundleLayout.ChecksPatchFile);
        var parts = new List<ReviewLayerItemPart>();
        var present = new List<string>();
        foreach (var (id, fields) in PatchedChecks(patch))
        {
            var check = Find(upstream, id);
            parts.Add(ReviewLayerItemPart.Of(id, item?.Part(id), check is null ? null : FieldsHash(check, fields)));
            if (check is not null)
                present.Add(CheckHash(check));
        }

        var hash = Sha(string.Join("\n", present.Order(StringComparer.Ordinal)));
        return new ReviewLayerItemState(layer, ReviewBundleLayout.ChecksPatchFile, ReviewLockItem.ChecksKind, StateOf(item is not null, parts, item?.BaseHash, hash))
        {
            BaseLayer = item?.BaseLayer, LockedHash = item?.BaseHash, Hash = hash, Parts = parts,
        };
    }

    public static ReviewLockItem ChecksLock(ReviewChecksPatch patch, IReadOnlyDictionary<string, ReviewCheck> upstream, string baseLayer)
    {
        var parts = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var present = new List<string>();
        foreach (var (id, fields) in PatchedChecks(patch))
        {
            if (Find(upstream, id) is not { } check)
                continue;
            parts[id] = FieldsHash(check, fields);
            present.Add(CheckHash(check));
        }

        var patched = upstream.Values.ToDictionary(c => c.Id, c => c, StringComparer.OrdinalIgnoreCase);
        patch.Apply(patched, []);
        return new ReviewLockItem(ReviewLockItem.ChecksKind)
        {
            BaseLayer = baseLayer, BaseHash = Sha(string.Join("\n", present.Order(StringComparer.Ordinal))), Parts = parts,
            ResolvedHash = Sha(string.Join("\n", PatchedChecks(patch).Select(p => Find(patched, p.Id)).OfType<ReviewCheck>().Select(CheckHash))),
        };
    }

    private static ReviewCheck? Find(IReadOnlyDictionary<string, ReviewCheck> checks, string id) =>
        checks.TryGetValue(id, out var check) ? check : checks.FirstOrDefault(c => string.Equals(c.Key, id, StringComparison.OrdinalIgnoreCase)).Value;

    // ---- keyed files and whole copies (CARD-2338 S3) ----

    /// <summary>
    /// A keyed part's state: unlocked when the lock names no old value; touched when the recorded value (or the recorded absence) differs
    /// from the parent's value now; gone (a conflict) when the parent removed a value the layer was locked against.
    /// </summary>
    public static ReviewLayerItemPart KeyedPart(string name, string? locked, string? now)
    {
        var state = locked is null ? ReviewLayerItemPart.New
            : locked == ReviewLockItem.Absent ? (now is null ? ReviewLayerItemPart.Same : ReviewLayerItemPart.Changed)
            : now is null ? ReviewLayerItemPart.Gone
            : string.Equals(locked, now, StringComparison.OrdinalIgnoreCase) ? ReviewLayerItemPart.Same : ReviewLayerItemPart.Changed;
        return new ReviewLayerItemPart(name, state, locked, now ?? ReviewLockItem.Absent);
    }

    /// <summary>
    /// The state of a keyed or copy item: as <see cref="StateOf"/>, except that a part the lock does not record (an older or short lock)
    /// leaves the item unlocked rather than current, so a missing old value never reads as no change.
    /// </summary>
    public static string LockedStateOf(bool locked, IReadOnlyList<ReviewLayerItemPart> parts, string? lockedBase, string? baseNow)
    {
        if (parts.Any(p => p.State == ReviewLayerItemPart.Gone))
            return ReviewDriftStates.Conflict;
        if (!locked)
            return ReviewDriftStates.Unlocked;
        if (parts.Any(p => p.State == ReviewLayerItemPart.Changed))
            return ReviewDriftStates.DriftedTouched;
        if (parts.Any(p => p.State == ReviewLayerItemPart.New))
            return ReviewDriftStates.Unlocked;
        return StateOf(true, parts, lockedBase, baseNow);
    }

    /// <summary>
    /// A keyed file's state (<c>policy.yaml</c>, <c>models.yaml</c>) against the parent's file of the same name, one part per key the layer
    /// sets. Null when the layer sets no key, or when either file does not read (a problem: the comparison is incomplete).
    /// </summary>
    public static ReviewLayerItemState? Keyed(string layer, string path, string text, ReviewLayerUpstream upstream, ReviewLayerLock locks, List<string>? problems)
    {
        if (ReadKeyed(layer, path, text, upstream, problems) is not (var mine, var parent, var parentHash) || mine.Parts.Count == 0)
            return null;
        var item = locks.Item(path);
        var parts = mine.Parts.Keys.Select(id => KeyedPart(id, item?.Part(id), parent.HashAt(id))).ToList();
        return new ReviewLayerItemState(layer, path, ReviewLockItem.KeyedKind, LockedStateOf(item is not null, parts, item?.BaseHash, parentHash))
        {
            BaseLayer = item?.BaseLayer ?? upstream.Parent, LockedHash = item?.BaseHash, Hash = parentHash, Parts = parts,
        };
    }

    /// <summary>The lock of a keyed file: the parent file's digest, each key's parent hash (or <see cref="ReviewLockItem.Absent"/>) and its canonical text.</summary>
    public static ReviewLockItem? KeyedLock(string layer, string path, string text, ReviewLayerUpstream upstream, IDictionary<string, string> texts,
        List<string>? problems)
    {
        if (ReadKeyed(layer, path, text, upstream, problems) is not (var mine, var parent, var parentHash) || mine.Parts.Count == 0)
            return null;
        var parts = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var id in mine.Parts.Keys)
        {
            if (parent.ValueAt(id) is { } value)
                texts[parts[id] = Sha(value)] = value;
            else
                parts[id] = ReviewLockItem.Absent;
        }

        return new ReviewLockItem(ReviewLockItem.KeyedKind) { BaseLayer = upstream.Parent, BaseHash = parentHash, Parts = parts, ResolvedHash = mine.Digest };
    }

    private static (ReviewKeyedFile Mine, ReviewKeyedFile Parent, string ParentHash)? ReadKeyed(string layer, string path, string text, ReviewLayerUpstream upstream,
        List<string>? problems)
    {
        if (ReviewKeyedFile.Read(path, text, out var problem) is not { } mine)
        {
            problems?.Add($"{layer}: {path} could not be compared with its parent ({problem}); no lock is proposed for it.");
            return null;
        }

        // CARD-2338 S4: over several layers below (a repo root) the parent is their keyed files overlaid in layer order.
        if (upstream.Keyed is { } overlaid && overlaid.TryGetValue(path, out var composed))
        {
            if (composed is null)
            {
                problems?.Add($"{layer}: {path} could not be compared with the layers below it (a lower layer's {path} does not read); no lock is proposed for it.");
                return null;
            }

            return (mine, composed, composed.Digest);
        }

        var parentText = upstream.ParentFiles.GetValueOrDefault(path);
        if (ReviewKeyedFile.Read(path, parentText, out problem) is not { } parent)
        {
            problems?.Add($"{layer}: {path} could not be compared with {upstream.Parent}'s {path} ({problem}); no lock is proposed for it.");
            return null;
        }

        return (mine, parent, parentText is null ? ReviewLockItem.Absent : parent.Digest);
    }

    /// <summary>
    /// A whole copy's state: the parent check with the same id (the copy replaces it in the catalogue) or the parent template at the same path.
    /// A copy whose counterpart is gone while the lock records one is a conflict; a file with neither is the layer's own and no item.
    /// </summary>
    public static ReviewLayerItemState? Copy(string layer, string path, string text, ReviewLayerUpstream upstream, ReviewLayerLock locks)
    {
        var item = locks.Item(path);
        var counterpart = CopyCounterpart(path, text, upstream);
        ReviewLayerItemPart part;
        if (counterpart is null)
        {
            if (item?.Parts.FirstOrDefault() is not { Key: not null } recorded)
                return null;
            part = new ReviewLayerItemPart(recorded.Key, ReviewLayerItemPart.Gone, recorded.Value, null);
        }
        else
        {
            part = ReviewLayerItemPart.Of(counterpart.Value.Name, item?.Part(counterpart.Value.Name), counterpart.Value.Hash);
        }

        return new ReviewLayerItemState(layer, path, ReviewLockItem.CopyKind, LockedStateOf(item is not null, [part], item?.BaseHash, counterpart?.Hash))
        {
            BaseLayer = item?.BaseLayer ?? upstream.Parent, LockedHash = item?.BaseHash, Hash = counterpart?.Hash, Parts = [part],
        };
    }

    /// <summary>The lock of a whole copy: its counterpart's identity and whole-content hash, with the counterpart's text.</summary>
    public static ReviewLockItem? CopyLock(string path, string text, ReviewLayerUpstream upstream, IDictionary<string, string> texts)
    {
        if (CopyCounterpart(path, text, upstream) is not (var name, var hash, var body))
            return null;
        if (body is not null)
            texts[hash] = body;
        return new ReviewLockItem(ReviewLockItem.CopyKind)
        {
            BaseLayer = upstream.Parent, BaseHash = hash, Parts = new Dictionary<string, string>(StringComparer.Ordinal) { [name] = hash },
            ResolvedHash = Sha(WholeText(text)),
        };
    }

    /// <summary>
    /// What a whole copy replaces: for <c>checks/*.md</c> the upstream check with the copy's id (the parent's file text, else the check's text), for a
    /// template or prompt the parent's file at the same path; either text with line endings and trailing space normalized, hashed whole (D-3), so a
    /// parent edit to flags, related files or an <c>@humans</c> section is drift for the copy as much as a prompt or severity edit.
    /// </summary>
    private static (string Name, string Hash, string? Text)? CopyCounterpart(string path, string text, ReviewLayerUpstream upstream)
    {
        if (path.StartsWith(ReviewBundleLayout.ChecksFolder, StringComparison.Ordinal))
        {
            if (ReviewCheckParser.Parse(text, path).Check?.Id is not { } id || upstream.Checks is not { } checks || Find(checks, id) is not { } check)
                return null;
            var file = upstream.ParentFiles.Where(f => f.Key.StartsWith(ReviewBundleLayout.ChecksFolder, StringComparison.Ordinal)
                    && f.Key.EndsWith(".md", StringComparison.OrdinalIgnoreCase)).OrderBy(f => f.Key, StringComparer.Ordinal)
                .FirstOrDefault(f => string.Equals(ReviewCheckParser.Parse(f.Value, f.Key).Check?.Id, check.Id, StringComparison.OrdinalIgnoreCase)).Value;
            var body = WholeText(file ?? check.Text);
            return (check.Id, Sha(body), body);
        }

        return upstream.ParentFiles.GetValueOrDefault(path) is { } parent ? (path, Sha(WholeText(parent)), WholeText(parent)) : null;
    }

    /// <summary>A whole file's text as a copy compares it: LF line endings, no trailing whitespace at the end.</summary>
    public static string WholeText(string text) => text.ReplaceLineEndings("\n").TrimEnd();

    // ---- a bundle's items ----

    /// <summary>
    /// Every override of a bundle (<paramref name="files"/>) against <paramref name="upstream"/>, in file order: its prompt patches, its
    /// workflow overlay and its checks patch. A patch file that does not read is not an item (the run reports it as invalid).
    /// CARD-2338 S3: then its keyed files (<c>policy.yaml</c>, <c>models.yaml</c>) and its whole copies of a parent check or template. A
    /// keyed file that does not read, here or in the parent, is no item and a problem in <paramref name="problems"/>: its comparison is
    /// incomplete, so no lock is proposed for the bundle.
    /// </summary>
    public static IReadOnlyList<ReviewLayerItemState> Detect(string layer, IReadOnlyDictionary<string, string> files, ReviewLayerUpstream upstream, ReviewLayerLock locks,
        List<string>? problems = null)
    {
        var items = new List<ReviewLayerItemState>();
        foreach (var (path, text) in files.Where(f => ReviewPromptPatchFile.IsPatch(f.Key)).OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            var patch = ReviewPromptPatchFile.Parse(text, layer, 0, path);
            if (patch.Problem is not null)
                continue;
            var found = upstream.Prompt(patch.Target);
            items.Add(Prompt(layer, patch, found?.Doc, found?.Layer, locks));
        }

        foreach (var (path, _) in files.Where(f => ReviewDeckPrompts.IsDeckPromptFile(f.Key)).OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            if (ReviewDeckPrompts.TargetOf(path) is not { } target)
                continue;
            var found = upstream.Prompt(target);
            items.Add(DeckFile(layer, path, target, found?.Doc, found?.Layer, locks));
        }

        if (files.GetValueOrDefault(ReviewBundleLayout.WorkflowFile) is { Length: > 0 } overlay && upstream.Graph is { } graph)
            items.Add(Workflow(layer, overlay, graph, locks));
        if (ReviewChecksPatch.Parse(files.GetValueOrDefault(ReviewBundleLayout.ChecksPatchFile), layer, []) is { } checksPatch && upstream.Checks is { } checks)
            items.Add(Checks(layer, checksPatch, checks, locks));
        foreach (var path in new[] { ReviewBundleLayout.PolicyFile, ReviewBundleLayout.ModelsFile })
        {
            if (files.GetValueOrDefault(path) is { } keyed && Keyed(layer, path, keyed, upstream, locks, problems) is { } item)
                items.Add(item);
        }

        foreach (var (path, text) in files.Where(f => ReviewLayerMergeInputs.IsCopy(f.Key)).OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            if (Copy(layer, path, text, upstream, locks) is { } item)
                items.Add(item);
        }

        return items;
    }

    /// <summary>
    /// The per-item lock of a bundle's overrides (<paramref name="files"/>) against <paramref name="upstream"/>, with the last merged texts of
    /// their touched parts: what Antiphon writes in <c>sources.lock</c> after a merge (or proposes for a bundle with no lock). CARD-2338 S3: with
    /// its keyed files and whole copies; a keyed file that does not read is left out and named in <paramref name="problems"/> as of <paramref name="label"/>.
    /// </summary>
    public static (IReadOnlyDictionary<string, ReviewLockItem> Items, IReadOnlyDictionary<string, string> Texts) Lock(IReadOnlyDictionary<string, string> files,
        ReviewLayerUpstream upstream, List<string>? problems = null, string label = "layer")
    {
        var items = new SortedDictionary<string, ReviewLockItem>(StringComparer.Ordinal);
        var texts = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (path, text) in files.Where(f => ReviewPromptPatchFile.IsPatch(f.Key)))
        {
            var patch = ReviewPromptPatchFile.Parse(text, "layer", 0, path);
            if (patch.Problem is null && upstream.Prompt(patch.Target) is { } found)
                items[path] = PromptLock(patch, found.Doc, found.Layer, texts);
        }

        foreach (var (path, text) in files.Where(f => ReviewDeckPrompts.IsDeckPromptFile(f.Key)))
        {
            if (ReviewDeckPrompts.TargetOf(path) is not { } target || upstream.Prompt(target) is not { } found)
                continue;
            var doc = ReviewPromptAnchors.Parse(text, "layer");
            var parts = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var section in found.Doc.Sections)
            {
                if (section.Anchor is null)
                    continue;
                parts[section.Anchor] = section.UpstreamHash;
                texts[section.UpstreamHash] = section.Text;
            }

            items[path] = new ReviewLockItem(ReviewLockItem.PromptKind)
            {
                Patches = target, BaseLayer = found.Layer, BaseHash = DocHash(found.Doc), Parts = parts,
                ResolvedHash = ReviewPromptAnchors.Hash(doc.Render()),
            };
        }

        if (files.GetValueOrDefault(ReviewBundleLayout.WorkflowFile) is { Length: > 0 } overlay && upstream.Graph is { } graph)
            items[ReviewBundleLayout.WorkflowFile] = WorkflowLock(overlay, graph, upstream.Parent, texts);
        if (ReviewChecksPatch.Parse(files.GetValueOrDefault(ReviewBundleLayout.ChecksPatchFile), "layer", []) is { } checksPatch && upstream.Checks is { } checks)
            items[ReviewBundleLayout.ChecksPatchFile] = ChecksLock(checksPatch, checks, upstream.Parent);
        foreach (var path in new[] { ReviewBundleLayout.PolicyFile, ReviewBundleLayout.ModelsFile })
        {
            if (files.GetValueOrDefault(path) is { } keyed && KeyedLock(label, path, keyed, upstream, texts, problems) is { } item)
                items[path] = item;
        }

        foreach (var (path, text) in files.Where(f => ReviewLayerMergeInputs.IsCopy(f.Key)))
        {
            if (CopyLock(path, text, upstream, texts) is { } item)
                items[path] = item;
        }

        return (items, texts);
    }
}

/// <summary>
/// GitHub #177: Antiphon's own defaults, the upstream below every bundle: the effective default workflow (the default graph with the
/// instance overlay, GitHub #81) and the instance's check catalogue (seeds and instance checks). The built-in brief needs no input.
/// </summary>
public sealed record ReviewLayerSystem(WorkflowDefinition? Graph, IReadOnlyDictionary<string, ReviewCheck> Checks)
{
    public static readonly ReviewLayerSystem None = new(null, new Dictionary<string, ReviewCheck>(StringComparer.OrdinalIgnoreCase));

    /// <summary>The system defaults from the services that hold them; either may be missing (a test host), and then that kind has no upstream.</summary>
    public static ReviewLayerSystem From(IServiceProvider services) =>
        Of(services.GetService(typeof(ReviewWorkflowService)) as ReviewWorkflowService, services.GetService(typeof(ReviewCheckCatalogue)) as ReviewCheckCatalogue);

    /// <summary>The system defaults: the effective default workflow and the instance catalogue; a missing service leaves that kind without upstream.</summary>
    public static ReviewLayerSystem Of(ReviewWorkflowService? workflows, ReviewCheckCatalogue? catalogue)
    {
        var graph = workflows is null ? null : workflows.ResolveEffective().Workflow ?? workflows.Default;
        var checks = catalogue?.LoadLocal().Checks ?? [];
        return new ReviewLayerSystem(graph, checks.GroupBy(c => c.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase));
    }
}

/// <summary>
/// GitHub #177: the upstream one bundle's overrides are written against: its parent bundle's files (<see cref="Parent"/> names it:
/// <c>org</c>, or <c>system</c> for the org layer) over Antiphon's defaults. The workflow graph is the effective default with the
/// parent's overlay; the checks are the instance catalogue with the parent's checks and checks patch; a prompt is the parent's text
/// (the built-in brief for <c>reviewer-brief</c>, an instance or seed check's text for a check the parent does not define).
/// </summary>
public sealed record ReviewLayerUpstream(string Parent, IReadOnlyDictionary<string, string> ParentFiles, WorkflowDefinition? Graph,
    IReadOnlyDictionary<string, ReviewCheck>? Checks, ReviewLayerSystem System)
{
    public static ReviewLayerUpstream Of(string parent, IReadOnlyDictionary<string, string> parentFiles, ReviewLayerSystem system)
    {
        var graph = system.Graph;
        if (graph is not null && parentFiles.GetValueOrDefault(ReviewBundleLayout.WorkflowFile) is { Length: > 0 } overlay)
            graph = ReviewWorkflowOverlay.ApplyStack(graph, [(parent, overlay)]).Effective;
        var checks = new Dictionary<string, ReviewCheck>(system.Checks, StringComparer.OrdinalIgnoreCase);
        foreach (var (path, text) in parentFiles.Where(f => f.Key.StartsWith(ReviewBundleLayout.ChecksFolder, StringComparison.Ordinal)
                     && f.Key.EndsWith(".md", StringComparison.OrdinalIgnoreCase)).OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            if (ReviewCheckParser.Parse(text, $"{ReviewCheck.BundlePrefix}{parent}:{path}").Check is { } check)
                checks[check.Id] = check;
        }

        ReviewChecksPatch.Parse(parentFiles.GetValueOrDefault(ReviewBundleLayout.ChecksPatchFile), parent, [])?.Apply(checks, []);
        return new ReviewLayerUpstream(parent, parentFiles, graph, checks, system);
    }

    /// <summary>
    /// CARD-2338 S4: keyed files (<c>policy.yaml</c>, <c>models.yaml</c>) of several lower layers, overlaid part by part in layer order; null for a
    /// file one of the layers holds but that does not read. A file no lower layer holds is not here (the repo root's override of it is new).
    /// </summary>
    public IReadOnlyDictionary<string, ReviewKeyedFile?>? Keyed { get; init; }

    /// <summary>
    /// CARD-2338 S4: the upstream of a repo root: the ordered layers below it (<paramref name="lower"/>: org, team, facets, as the run stamped them)
    /// over Antiphon's defaults, each kind by lower-layer precedence: the workflow graph with every lower overlay staged in order, the checks with
    /// each layer's checks and checks patch in order, a prompt, template or copied check from the nearest layer holding it, and the keyed files
    /// overlaid part by part. The repo root, path layers, run overrides and candidate files are never passed in: they never supply the parent.
    /// <see cref="Parent"/> is the kind of the nearest lower layer (<c>system</c> when there is none).
    /// </summary>
    public static ReviewLayerUpstream Of(IReadOnlyList<ReviewBundle> lower, ReviewLayerSystem system)
    {
        if (lower.Count == 0)
            return Of(ReviewLayerLock.SystemParent, new Dictionary<string, string>(StringComparer.Ordinal), system);
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var keyed = new SortedDictionary<string, ReviewKeyedFile?>(StringComparer.Ordinal);
        var checks = new Dictionary<string, ReviewCheck>(system.Checks, StringComparer.OrdinalIgnoreCase);
        var overlays = new List<(string Layer, string Yaml)>();
        foreach (var bundle in lower)
        {
            var own = bundle.ScopedFiles;
            if (own.GetValueOrDefault(ReviewBundleLayout.WorkflowFile) is { Length: > 0 } overlay)
                overlays.Add((bundle.Label, overlay));
            foreach (var (path, text) in own.Where(f => f.Key.StartsWith(ReviewBundleLayout.ChecksFolder, StringComparison.Ordinal)
                         && f.Key.EndsWith(".md", StringComparison.OrdinalIgnoreCase)).OrderBy(f => f.Key, StringComparer.Ordinal))
            {
                if (ReviewCheckParser.Parse(text, $"{ReviewCheck.BundlePrefix}{bundle.Label}:{path}").Check is not { } check)
                    continue;
                checks[check.Id] = check;
                // The nearest layer's file is the check's text: a lower layer's file for the same id is no longer its counterpart.
                foreach (var shadowed in files.Where(f => f.Key.StartsWith(ReviewBundleLayout.ChecksFolder, StringComparison.Ordinal)
                             && string.Equals(ReviewCheckParser.Parse(f.Value, f.Key).Check?.Id, check.Id, StringComparison.OrdinalIgnoreCase))
                             .Select(f => f.Key).ToList())
                    files.Remove(shadowed);
                files[path] = text;
            }

            ReviewChecksPatch.Parse(own.GetValueOrDefault(ReviewBundleLayout.ChecksPatchFile), bundle.Label, [])?.Apply(checks, []);
            foreach (var path in new[] { ReviewBundleLayout.PolicyFile, ReviewBundleLayout.ModelsFile })
            {
                if (own.GetValueOrDefault(path) is not { } text)
                    continue;
                var read = ReviewKeyedFile.Read(path, text, out _);
                keyed[path] = read is null || (keyed.TryGetValue(path, out var below) && below is null) ? null
                    : ReviewKeyedFile.Overlay(below ?? ReviewKeyedFile.Empty, read);
            }

            foreach (var (path, text) in own.Where(f => f.Key.StartsWith(ReviewBundleLayout.PromptsFolder, StringComparison.Ordinal)
                         || f.Key == ReviewBundleLayout.ChecksPatchFile))
                files[path] = text;
        }

        var graph = system.Graph is { } baseline && overlays.Count > 0 ? ReviewWorkflowOverlay.ApplyStack(baseline, overlays).Effective : system.Graph;
        return new ReviewLayerUpstream(lower[^1].Kind, files, graph, checks, system) { Keyed = keyed };
    }

    /// <summary>The upstream document of a prompt and the layer it comes from, or null when no upstream defines it.</summary>
    public (ReviewPromptDocument Doc, string Layer)? Prompt(string target)
    {
        if (target == ReviewPromptTargets.ReviewerBrief)
            return (DelegationReviewAgentRunner.CanonicalBrief(), ReviewLayerLock.SystemParent);
        if (ReviewDeckPrompts.IsDeckTarget(target))
        {
            if (ReviewDeckPrompts.UpstreamDocument(target, ParentFiles) is not { } deck)
                return null;
            var file = ReviewDeckPrompts.FileOf(ReviewDeckPrompts.CanonicalTarget(target)!);
            return (deck, ParentFiles.ContainsKey(file) ? Parent : ReviewLayerLock.SystemParent);
        }

        if (ReviewPromptLockHashes.Upstream(target, ParentFiles) is { } doc)
            return (doc, Parent);
        if (target.StartsWith(ReviewPromptTargets.CheckPrefix, StringComparison.Ordinal)
            && Checks?.GetValueOrDefault(target[ReviewPromptTargets.CheckPrefix.Length..]) is { Text: { } text })
            return (ReviewPromptAnchors.Parse(text, "parent", ReviewPromptAnchors.CheckHeading), ReviewLayerLock.SystemParent);
        return null;
    }
}

/// <summary>
/// CARD-2338 S3: one keyed file (<c>policy.yaml</c> or <c>models.yaml</c>) as the lock compares it: each part by id with its canonical value
/// (canonical JSON: mapping keys sorted, plain numbers, booleans and nulls normalized, sequences and model routes as one value), and the
/// digest of them all. In <c>models.yaml</c> a part is one entry of <c>tiers</c>, <c>reviewerCounts</c>, <c>categories</c> or <c>paths</c>
/// (names other than paths compared case-insensitively, as the resolver reads them) or <c>chainFallback</c>; in <c>policy.yaml</c> a part
/// is one leaf (a scalar, a sequence or an empty mapping). A part id joins its keys with dots and quotes a key that is not a plain name.
/// </summary>
public sealed partial class ReviewKeyedFile
{
    private static readonly string[] ModelSections = ["tiers", ReviewBundleModels.ReviewerCountsSection, "categories", "paths"];

    private ReviewKeyedFile(IReadOnlyDictionary<string, string> parts)
    {
        Parts = parts;
        Digest = ReviewLayerDrift.Sha(string.Join("\n", parts.Select(p => $"{p.Key}\u0001{p.Value}")));
    }

    public static readonly ReviewKeyedFile Empty = new(new SortedDictionary<string, string>(StringComparer.Ordinal));

    /// <summary>
    /// CARD-2338 S4: <paramref name="upper"/> over <paramref name="lower"/>, part by part: an upper part replaces the lower part with its id, the
    /// lower parts below it and a lower value above it, as a later layer's key replaces an earlier one's.
    /// </summary>
    public static ReviewKeyedFile Overlay(ReviewKeyedFile lower, ReviewKeyedFile upper)
    {
        var parts = new SortedDictionary<string, string>(lower.Parts.ToDictionary(), StringComparer.Ordinal);
        foreach (var (id, value) in upper.Parts)
        {
            foreach (var replaced in parts.Keys.Where(k => k == id || k.StartsWith(id + ".", StringComparison.Ordinal)
                         || id.StartsWith(k + ".", StringComparison.Ordinal)).ToList())
                parts.Remove(replaced);
            parts[id] = value;
        }

        return new ReviewKeyedFile(parts);
    }

    /// <summary>Each part's canonical value by id, in ordinal id order.</summary>
    public IReadOnlyDictionary<string, string> Parts { get; }

    public string Digest { get; }

    /// <summary>
    /// The file's parts; an absent or empty file has none. Null, with the <paramref name="problem"/>, for a file that is not YAML, whose root is
    /// not a mapping, or (for <c>models.yaml</c>) with a section the resolver does not read.
    /// </summary>
    public static ReviewKeyedFile? Read(string path, string? yaml, out string? problem)
    {
        problem = null;
        if (string.IsNullOrWhiteSpace(yaml))
            return Empty;
        YamlNode root;
        try
        {
            var stream = SafeYaml.Load(yaml);
            if (stream.Documents.Count == 0)
                return Empty;
            root = stream.Documents[0].RootNode;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            problem = "it is not valid YAML";
            return null;
        }

        if (root is YamlScalarNode { Value: null or "" or "~" })
            return Empty;
        if (root is not YamlMappingNode mapping)
        {
            problem = "its root is not a mapping";
            return null;
        }

        var parts = new SortedDictionary<string, string>(StringComparer.Ordinal);
        problem = path == ReviewBundleLayout.ModelsFile ? Models(mapping, parts) : Leaves(mapping, [], parts);
        return problem is null ? new ReviewKeyedFile(parts) : null;
    }

    /// <summary>
    /// The parent's value that one of the layer's parts overrides: the part itself, else the parent's parts below it (one mapping), else the
    /// parent's value above it (a scalar where the layer sets a mapping). Null when the parent has none.
    /// </summary>
    public string? ValueAt(string id)
    {
        if (Parts.TryGetValue(id, out var value))
            return value;
        var below = Parts.Where(p => p.Key.StartsWith(id + ".", StringComparison.Ordinal)).ToList();
        if (below.Count > 0)
            return "{" + string.Join(",", below.Select(p => $"{Json(p.Key[(id.Length + 1)..])}:{p.Value}")) + "}";
        var above = Parts.FirstOrDefault(p => id.StartsWith(p.Key + ".", StringComparison.Ordinal));
        return above.Key is null ? null : "{" + $"{Json(above.Key)}:{above.Value}" + "}";
    }

    /// <summary>The hash of <see cref="ValueAt"/>, or null.</summary>
    public string? HashAt(string id) => ValueAt(id) is { } value ? ReviewLayerDrift.Sha(value) : null;

    /// <summary>A part id: the keys joined with dots, each key that is not a plain name written as a JSON string.</summary>
    public static string Id(IEnumerable<string> keys) => string.Join(".", keys.Select(k => PlainKey().IsMatch(k) ? k : Json(k)));

    /// <summary>A YAML value as canonical JSON.</summary>
    public static string Canonical(YamlNode node) => node switch
    {
        YamlMappingNode map => "{" + string.Join(",", map.Children.Select(c => (Key: KeyOf(c.Key), c.Value)).OrderBy(c => c.Key, StringComparer.Ordinal)
            .Select(c => $"{Json(c.Key)}:{Canonical(c.Value)}")) + "}",
        YamlSequenceNode list => "[" + string.Join(",", list.Children.Select(Canonical)) + "]",
        YamlScalarNode scalar => Scalar(scalar),
        _ => "null",
    };

    private static string? Models(YamlMappingNode root, SortedDictionary<string, string> parts)
    {
        foreach (var (key, value) in root.Children)
        {
            var section = (key as YamlScalarNode)?.Value?.Trim();
            if (section == "chainFallback")
            {
                parts[section] = Canonical(value);
                continue;
            }

            if (section is null || !ModelSections.Contains(section, StringComparer.Ordinal))
                return $"'{section}' is not a models.yaml section";
            if (value is YamlScalarNode { Value: null or "" or "~" })
                continue;
            if (value is not YamlMappingNode entries)
                return $"'{section}' is not a mapping";
            foreach (var (name, route) in entries.Children)
            {
                if (name is not YamlScalarNode { Value: { } raw } || raw.Trim().Length == 0)
                    return $"'{section}' has a key that is not a name";
                var id = Id([section, section == "paths" ? raw.Trim() : raw.Trim().ToLowerInvariant()]);
                if (!parts.TryAdd(id, Canonical(route)))
                    return $"'{section}' sets {id} more than once";
            }
        }

        return null;
    }

    private static string? Leaves(YamlMappingNode map, List<string> keys, SortedDictionary<string, string> parts)
    {
        foreach (var (key, value) in map.Children)
        {
            if (key is not YamlScalarNode { Value: { } raw } || raw.Trim().Length == 0)
                return $"{(keys.Count == 0 ? "the root" : Id(keys))} has a key that is not a name";
            var path = new List<string>(keys) { raw.Trim() };
            if (value is YamlMappingNode { Children.Count: > 0 } child)
            {
                if (Leaves(child, path, parts) is { } problem)
                    return problem;
            }
            else if (!parts.TryAdd(Id(path), Canonical(value)))
            {
                return $"{Id(path)} is set more than once";
            }
        }

        return null;
    }

    private static string KeyOf(YamlNode key) => key is YamlScalarNode { Value: { } value } ? value.Trim() : Canonical(key);

    private static string Scalar(YamlScalarNode scalar)
    {
        var value = scalar.Value ?? "";
        if (scalar.Style is not (ScalarStyle.Plain or ScalarStyle.Any))
            return Json(value);
        var trimmed = value.Trim();
        if (trimmed.Length == 0 || trimmed == "~" || trimmed.Equals("null", StringComparison.OrdinalIgnoreCase))
            return "null";
        if (trimmed.Equals("true", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("false", StringComparison.OrdinalIgnoreCase))
            return trimmed.ToLowerInvariant();
        return Number().IsMatch(trimmed) && decimal.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            ? number.ToString("G29", CultureInfo.InvariantCulture)
            : Json(trimmed);
    }

    private static string Json(string value) => JsonSerializer.Serialize(value, QuoteJson);

    private static readonly JsonSerializerOptions QuoteJson = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    [GeneratedRegex(@"^[A-Za-z0-9_-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex PlainKey();

    [GeneratedRegex(@"^[-+]?(\d+(\.\d*)?|\.\d+)([eE][-+]?\d+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex Number();
}
