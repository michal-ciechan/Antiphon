using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Deck;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review.Layers;

/// <summary>
/// GitHub #68 (layer overrides): what a re-merge of one layer onto a moved upstream works from. Every override is classed per item against
/// the bundle lock (GitHub #177; for an override the lock does not record, against the parent at the commit the layer was written on), so
/// only <c>drifted-touched</c> and <c>conflict</c> items need the agent; each comes with three versions per touched part (the upstream text
/// at the locked hash, the new upstream text, the override). CARD-2338 S3: whole copies of a parent check (by check id) or template (by
/// path) and keyed files (<c>policy.yaml</c>, <c>models.yaml</c>, per key) are lock items too, detected by <see cref="ReviewLayerDrift"/>;
/// the text the lock records for a part wins over the parent at the historical commit, which only fills a part the lock does not record.
/// Also: the guards the layer is under, and the size of a proposal and the guarded parts it touches (the gate).
/// </summary>
public static class ReviewLayerMergeInputs
{
    public const string CopyKind = ReviewLockItem.CopyKind;
    public const string KeyedKind = ReviewLockItem.KeyedKind;

    /// <summary>
    /// Every override of the layer (<paramref name="ours"/>) against the new upstream (<paramref name="theirs"/>), with its state and parts.
    /// CARD-2338 S3: a keyed file that does not read, and a keyed or copy part with neither a recorded nor a historical old value, is a
    /// problem in <paramref name="problems"/>: the comparison is incomplete, so the re-merge stays with a person.
    /// </summary>
    public static IReadOnlyList<ReviewLayerMergeItem> Items(string layer, IReadOnlyDictionary<string, string> ours, IReadOnlyDictionary<string, string> baseFiles,
        IReadOnlyDictionary<string, string> theirs, string parent, ReviewLayerSystem system, List<string>? problems = null)
    {
        var before = ReviewLayerUpstream.Of(parent, baseFiles, system);
        var after = ReviewLayerUpstream.Of(parent, theirs, system);
        var locks = EffectiveLock(ReviewLayerLock.Parse(ours.GetValueOrDefault(ReviewBundleLayout.LockFile)), ours, before);
        var (_, now) = ReviewLayerDrift.Lock(ours, after);
        var items = new List<ReviewLayerMergeItem>();
        foreach (var state in ReviewLayerDrift.Detect(layer, ours, after, locks, problems))
        {
            var whole = state.Kind is KeyedKind or CopyKind;
            foreach (var part in state.Parts.Where(p => whole && p.State == ReviewLayerItemPart.New))
                problems?.Add($"{layer}: {state.File}: the lock records no old value for {part.Name} and the parent at the commit the layer was written on "
                    + "gives none; the comparison is incomplete.");
            var parts = state.Parts.Select(p => new ReviewLayerMergePart(p.Name, p.State, p.Locked, p.Now,
                whole ? locks.Text(p.Locked) : locks.Text(p.Locked) ?? PartText(before, state, p.Name, ours),
                whole ? now.GetValueOrDefault(p.Now ?? "") : p.Now is null ? null : PartText(after, state, p.Name, ours))).ToList();
            items.Add(new ReviewLayerMergeItem(state.File, state.Kind, state.State, state.Target, parts, ours.GetValueOrDefault(state.File)));
        }

        return items;
    }

    /// <summary>
    /// The bundle lock, with every override it does not record locked against the parent the layer was written on (<paramref name="before"/>).
    /// CARD-2338 S3: a recorded keyed item keeps every part it records (an explicit absence included) and only a part it does not record is
    /// filled from <paramref name="before"/>; a recorded text wins over a reconstructed one.
    /// </summary>
    public static ReviewLayerLock EffectiveLock(ReviewLayerLock recorded, IReadOnlyDictionary<string, string> ours, ReviewLayerUpstream before)
    {
        var (items, texts) = ReviewLayerDrift.Lock(ours, before);
        var merged = new Dictionary<string, ReviewLockItem>(items, StringComparer.Ordinal);
        foreach (var (path, item) in recorded.Items)
        {
            if (item.Kind != KeyedKind || !items.TryGetValue(path, out var historical))
            {
                merged[path] = item;
                continue;
            }

            var parts = new Dictionary<string, string>(historical.Parts, StringComparer.Ordinal);
            foreach (var (name, hash) in item.Parts)
                parts[name] = hash;
            merged[path] = item with { Parts = parts };
        }

        var allTexts = new Dictionary<string, string>(texts, StringComparer.Ordinal);
        foreach (var (hash, text) in recorded.Texts)
            allTexts[hash] = text;
        return recorded with { Items = merged, Texts = allTexts };
    }

    /// <summary>A whole copy of a parent file: a check or a prompt that is neither an anchored patch nor a whole deck prompt file.</summary>
    public static bool IsCopy(string path) =>
        (path.StartsWith(ReviewBundleLayout.ChecksFolder, StringComparison.Ordinal) && path.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        || (path.StartsWith(ReviewBundleLayout.PromptsFolder, StringComparison.Ordinal) && !ReviewPromptPatchFile.IsPatch(path)
            && !ReviewDeckPrompts.IsDeckPromptFile(path)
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
