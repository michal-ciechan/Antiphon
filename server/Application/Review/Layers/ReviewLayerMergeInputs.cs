using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using YamlDotNet.RepresentationModel;

namespace Antiphon.Server.Application.Review.Layers;

/// <summary>
/// GitHub #68 (layer overrides): what a re-merge of one layer onto a moved upstream works from. Every override is classed per item against
/// the bundle lock (GitHub #177; for an override the lock does not record, against the parent at the commit the layer was written on), so
/// only <c>drifted-touched</c> and <c>conflict</c> items need the agent; each comes with three versions per touched part (the upstream text
/// at the locked hash, the new upstream text, the override). Whole copies of a parent file (<c>checks/*.md</c>, <c>prompts/*.md</c> or
/// <c>.tpl</c> at the parent's path) and keyed files (<c>policy.yaml</c>, <c>models.yaml</c>: touched when a key the layer sets changed
/// upstream) are items too. Also: the guards the layer is under, and the size of a proposal and the guarded parts it touches (the gate).
/// </summary>
public static class ReviewLayerMergeInputs
{
    public const string CopyKind = "copy";
    public const string KeyedKind = "keyed";

    /// <summary>Every override of the layer (<paramref name="ours"/>) against the new upstream (<paramref name="theirs"/>), with its state and parts.</summary>
    public static IReadOnlyList<ReviewLayerMergeItem> Items(string layer, IReadOnlyDictionary<string, string> ours, IReadOnlyDictionary<string, string> baseFiles,
        IReadOnlyDictionary<string, string> theirs, string parent, ReviewLayerSystem system)
    {
        var before = ReviewLayerUpstream.Of(parent, baseFiles, system);
        var after = ReviewLayerUpstream.Of(parent, theirs, system);
        var locks = EffectiveLock(ReviewLayerLock.Parse(ours.GetValueOrDefault(ReviewBundleLayout.LockFile)), ours, before);
        var items = new List<ReviewLayerMergeItem>();
        foreach (var state in ReviewLayerDrift.Detect(layer, ours, after, locks))
        {
            var parts = state.Parts.Select(p => new ReviewLayerMergePart(p.Name, p.State, p.Locked, p.Now,
                locks.Text(p.Locked) ?? PartText(before, state, p.Name, ours), p.Now is null ? null : PartText(after, state, p.Name, ours))).ToList();
            items.Add(new ReviewLayerMergeItem(state.File, state.Kind, state.State, state.Target, parts, ours.GetValueOrDefault(state.File)));
        }

        foreach (var (path, text) in ours.Where(f => IsCopy(f.Key)).OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            // A file at a path the parent did not have is the layer's own (a new check or prompt), not an override of the parent's.
            if (!baseFiles.TryGetValue(path, out var old))
                continue;
            var now = theirs.GetValueOrDefault(path);
            var part = new ReviewLayerMergePart(path, now is null ? ReviewLayerItemPart.Gone : Same(old, now) ? ReviewLayerItemPart.Same : ReviewLayerItemPart.Changed,
                ReviewLayerDrift.Sha(old), now is null ? null : ReviewLayerDrift.Sha(now), old, now);
            items.Add(new ReviewLayerMergeItem(path, CopyKind, now is null ? ReviewDriftStates.Conflict
                : part.State == ReviewLayerItemPart.Changed ? ReviewDriftStates.DriftedTouched : ReviewDriftStates.Current, null, [part], text));
        }

        foreach (var file in new[] { ReviewBundleLayout.PolicyFile, ReviewBundleLayout.ModelsFile })
        {
            if (ours.GetValueOrDefault(file) is not { Length: > 0 } mine || !baseFiles.TryGetValue(file, out var old))
                continue;
            var was = Leaves(old);
            var now = Leaves(theirs.GetValueOrDefault(file));
            var changed = was.Keys.Union(now.Keys).Where(k => was.GetValueOrDefault(k) != now.GetValueOrDefault(k)).ToList();
            var keys = Leaves(mine).Keys.ToList();
            var touched = changed.Where(k => keys.Any(m => Overlaps(m, k))).Order(StringComparer.Ordinal).ToList();
            var parts = touched.Select(k => new ReviewLayerMergePart(k, ReviewLayerItemPart.Changed, Hash(was.GetValueOrDefault(k)), Hash(now.GetValueOrDefault(k)),
                was.GetValueOrDefault(k), now.GetValueOrDefault(k))).ToList();
            items.Add(new ReviewLayerMergeItem(file, KeyedKind, touched.Count > 0 ? ReviewDriftStates.DriftedTouched
                : changed.Count > 0 ? ReviewDriftStates.DriftedClean : ReviewDriftStates.Current, null, parts, mine));
        }

        return items;
    }

    /// <summary>The bundle lock, with every override it does not record locked against the parent the layer was written on (<paramref name="before"/>).</summary>
    public static ReviewLayerLock EffectiveLock(ReviewLayerLock recorded, IReadOnlyDictionary<string, string> ours, ReviewLayerUpstream before)
    {
        var (items, texts) = ReviewLayerDrift.Lock(ours, before);
        var merged = new Dictionary<string, ReviewLockItem>(items, StringComparer.Ordinal);
        foreach (var (path, item) in recorded.Items)
            merged[path] = item;
        var allTexts = new Dictionary<string, string>(texts, StringComparer.Ordinal);
        foreach (var (hash, text) in recorded.Texts)
            allTexts[hash] = text;
        return recorded with { Items = merged, Texts = allTexts };
    }

    /// <summary>A whole copy of a parent file: a check or a prompt that is not an anchored patch.</summary>
    public static bool IsCopy(string path) =>
        (path.StartsWith(ReviewBundleLayout.ChecksFolder, StringComparison.Ordinal) && path.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        || (path.StartsWith(ReviewBundleLayout.PromptsFolder, StringComparison.Ordinal) && !ReviewPromptPatchFile.IsPatch(path)
            && (path.EndsWith(".md", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".tpl", StringComparison.OrdinalIgnoreCase)));

    /// <summary>The upstream text of one part an item touches: the anchor's section, the node's definition or the patched check's fields.</summary>
    private static string? PartText(ReviewLayerUpstream upstream, ReviewLayerItemState item, string part, IReadOnlyDictionary<string, string> ours)
    {
        switch (item.Kind)
        {
            case ReviewLockItem.PromptKind:
                return item.Target is { } target && upstream.Prompt(target) is { } found && found.Doc.Find(part) is >= 0 and var index
                    ? found.Doc.Sections[index].Text
                    : null;
            case ReviewLockItem.WorkflowKind:
                return upstream.Graph?.Node(part) is { } node ? ReviewLayerDrift.NodeText(node) : null;
            case ReviewLockItem.ChecksKind:
                if (upstream.Checks is not { } checks || ReviewChecksPatch.Parse(ours.GetValueOrDefault(ReviewBundleLayout.ChecksPatchFile), "layer", []) is not { } patch)
                    return null;
                var check = checks.TryGetValue(part, out var exact) ? exact
                    : checks.FirstOrDefault(c => string.Equals(c.Key, part, StringComparison.OrdinalIgnoreCase)).Value;
                var fields = ReviewLayerDrift.PatchedChecks(patch).FirstOrDefault(p => string.Equals(p.Id, part, StringComparison.OrdinalIgnoreCase)).Fields;
                return check is null || fields is null ? null : ReviewLayerDrift.FieldsText(check, fields);
            default:
                return null;
        }
    }

    private static bool Same(string a, string b) => string.Equals(a.ReplaceLineEndings("\n").TrimEnd(), b.ReplaceLineEndings("\n").TrimEnd(), StringComparison.Ordinal);

    private static string? Hash(string? text) => text is null ? null : ReviewLayerDrift.Sha(text);

    /// <summary>One key path is the other, or above or below it (<c>approval</c> and <c>approval.blockMinConfidence</c>).</summary>
    private static bool Overlaps(string a, string b) =>
        a == b || a.StartsWith(b + ".", StringComparison.Ordinal) || b.StartsWith(a + ".", StringComparison.Ordinal);

    /// <summary>A YAML file's leaves by dotted key path (a list is one leaf, its items joined); empty for none or a file that does not read.</summary>
    public static IReadOnlyDictionary<string, string> Leaves(string? yaml)
    {
        var leaves = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(yaml))
            return leaves;
        try
        {
            var stream = SafeYaml.Load(yaml);
            if (stream.Documents.Count > 0)
                Walk(stream.Documents[0].RootNode, "");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A file that does not read has no keys; the run reports it.
        }

        return leaves;

        void Walk(YamlNode node, string path)
        {
            switch (node)
            {
                case YamlMappingNode map:
                    foreach (var (key, value) in map.Children)
                    {
                        if (key is YamlScalarNode { Value: { Length: > 0 } name })
                            Walk(value, path.Length == 0 ? name.Trim() : $"{path}.{name.Trim()}");
                    }

                    break;
                case YamlSequenceNode list:
                    leaves[path] = string.Join("\n", list.Children.Select(c => c is YamlScalarNode s ? s.Value ?? "" : c.ToString()));
                    break;
                case YamlScalarNode scalar:
                    leaves[path] = scalar.Value ?? "";
                    break;
            }
        }
    }

    /// <summary>
    /// The guards the layer is under: the instance's and its parent's (<paramref name="parent"/>, the parent bundle at the new upstream commit),
    /// with the layer's place in that stack. The layer's own guards bind only the layers below it.
    /// </summary>
    public static (ReviewGuardSet Guards, int LayerIndex) GuardsOf(ReviewLayerSettings settings, ReviewBundle? parent, ReviewBundle layer)
    {
        var bundles = parent is null ? new List<ReviewBundle> { layer } : [parent, layer];
        return (ReviewGuardSet.From(settings, bundles), bundles.Count - 1);
    }

    /// <summary>The guards in words, for the agent: each guard with the layer that set it, and the built-in locked anchors.</summary>
    public static IReadOnlyList<string> Describe(ReviewGuardSet guards, int layerIndex) =>
        ReviewPromptPatchSet.BuiltInLocks.Select(l => $"lockAnchors {l.Target}#{l.Anchor} (built in: append or prepend only)")
            .Concat(guards.Rules.Where(r => r.LayerIndex < layerIndex).Select(r => $"{r.Describe()} (set by {r.Layer})"))
            .ToList();

    /// <summary>A bundle of <paramref name="files"/> read from a repo, as the guards need it (its label and <c>layer.yaml</c>).</summary>
    public static ReviewBundle Bundle(string kind, string name, ReviewHost host, string repo, string root, string sha, IReadOnlyDictionary<string, string> files) =>
        new(kind, name, host, repo, root, sha, true, null, files, []);

    /// <summary>
    /// The guarded parts a proposal touches: for each file it changes, every anchor, check, node or key the old or new text names that a guard
    /// above the layer holds (a locked anchor, a locked or raise-only check, a locked node, a model tier or policy guard). Empty: none.
    /// </summary>
    public static IReadOnlyList<string> GuardHits(ReviewGuardSet guards, int layerIndex, IReadOnlyDictionary<string, string> ours,
        IReadOnlyDictionary<string, string> changed)
    {
        var hits = new List<string>();
        var anchorLocks = new ReviewPromptPatchSet([], [.. ReviewPromptPatchSet.BuiltInLocks, .. guards.AnchorLocks],
            new Dictionary<string, IReadOnlyDictionary<string, string>>()) { Guards = guards };
        foreach (var (path, text) in changed.OrderBy(c => c.Key, StringComparer.Ordinal))
        {
            var versions = new[] { ours.GetValueOrDefault(path), text }.OfType<string>().ToList();
            if (ReviewPromptPatchFile.IsPatch(path))
            {
                foreach (var patch in versions.Select(v => ReviewPromptPatchFile.Parse(v, "layer", layerIndex, path)).Where(p => p.Problem is null))
                {
                    foreach (var op in patch.Ops)
                    {
                        if (anchorLocks.LockOf(patch.Target, op.Anchor, layerIndex) is { } locked)
                            hits.Add($"{path}: {op.Op} {patch.Target}#{op.Anchor} touches an anchor locked by {locked.Layer}{(locked.Guard is { } g ? $" ({g})" : "")}");
                    }
                }
            }
            else if (path == ReviewBundleLayout.ChecksPatchFile)
            {
                foreach (var (id, fields) in versions.Select(v => ReviewChecksPatch.Parse(v, "layer", [])).OfType<ReviewChecksPatch>().SelectMany(ReviewLayerDrift.PatchedChecks))
                {
                    var rule = guards.LockedCheck(id, layerIndex) ?? (fields.Contains("requiresHuman") ? guards.HumanRaiseOnly(id, layerIndex) : null);
                    if (rule is not null)
                        hits.Add($"{path}: {string.Join(", ", fields)} of {id} touches a check guarded by {rule.Layer} ({rule.Describe()})");
                }
            }
            else if (path == ReviewBundleLayout.WorkflowFile)
            {
                foreach (var node in versions.SelectMany(ReviewLayerDrift.TouchedNodes).Distinct(StringComparer.Ordinal))
                {
                    if (guards.LockedNode(node, layerIndex) is { } rule)
                        hits.Add($"{path}: node {node} is locked by {rule.Layer} ({rule.Describe()})");
                }
            }
            else if (path.StartsWith(ReviewBundleLayout.ChecksFolder, StringComparison.Ordinal))
            {
                foreach (var id in versions.Select(v => ReviewCheckParser.Parse(v, path).Check?.Id).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (guards.LockedCheck(id, layerIndex) is { } rule)
                        hits.Add($"{path}: check {id} is locked by {rule.Layer} ({rule.Describe()})");
                }
            }
            else if (path == ReviewBundleLayout.ModelsFile && guards.Rules.FirstOrDefault(r => r.Kind == ReviewGuardKinds.Models && r.LayerIndex < layerIndex) is { } tier)
            {
                hits.Add($"{path}: model routes change while {tier.Layer} sets a minimum model tier ({tier.Describe()})");
            }
            else if (path == ReviewBundleLayout.PolicyFile && guards.Rules.FirstOrDefault(r => r.Kind == ReviewGuardKinds.Policy && r.LayerIndex < layerIndex) is { } policy)
            {
                hits.Add($"{path}: policy changes while {policy.Layer} guards policy ({policy.Describe()})");
            }
        }

        return hits.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>How many lines a proposal adds and removes over the layer's files (each line counted once per side, in any order).</summary>
    public static int DiffLines(IReadOnlyDictionary<string, string> ours, IReadOnlyDictionary<string, string> changed)
    {
        var total = 0;
        foreach (var (path, text) in changed)
        {
            var before = Lines(ours.GetValueOrDefault(path));
            var after = Lines(text);
            foreach (var line in after)
            {
                if (!before.Remove(line))
                    total++;
            }

            total += before.Count;
        }

        return total;

        static List<string> Lines(string? text) =>
            string.IsNullOrEmpty(text) ? [] : text.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n').Select(l => l.TrimEnd()).ToList();
    }
}
