using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Application.Review.Layers;

/// <summary>
/// GitHub #174 point 5: the upstreams the configured layer bundles track, as watched sources for the #68 watcher. Each org bundle
/// and each team bundle with its own <c>Review:Layers:Teams</c> entry records, per parent layer, where the parent lives and the
/// commit its overrides were written against: in <c>sources.lock</c> <c>parents</c> (written by Antiphon), else in <c>layer.yaml</c>
/// <c>pins</c>. A parent pin with a repo, a sha and a ref is watched as <c>layer-&lt;kind&gt;-&lt;name&gt;-from-&lt;parent&gt;</c> (mode
/// <c>layer</c>, read by no loader), so a moved upstream is the same open gate as a moved source.
/// </summary>
public static class ReviewLayerWatch
{
    /// <summary>The mode of a watched layer upstream: neither the checks nor the instructions loader reads it.</summary>
    public const string LayerMode = "layer";

    public const string NamePrefix = "layer-";

    /// <summary>
    /// One watched upstream: the watched source (the parent's repo, folder, pinned commit and ref), the layer that overrides it, and
    /// where that layer's bundle lives and the commit it was read at.
    /// </summary>
    public sealed record ParentSource(ReviewSourceSettings Source, string LayerKind, string LayerName, ReviewBundleSourceSettings LayerSource,
        string LayerRoot, string LayerSha, string Parent);

    public static async Task<IReadOnlyList<ParentSource>> SourcesAsync(CodeHostRouter router, ReviewLayerSettings layers, List<string> problems,
        CancellationToken ct)
    {
        var bundles = new List<(string Kind, string Name, ReviewBundleSourceSettings Source)>();
        if (layers.Org is { } org)
            bundles.Add((ReviewLayerKinds.Org, ReviewLayerKinds.Org, org));
        foreach (var (team, source) in layers.Teams.Where(t => !string.Equals(t.Key, ReviewLayerSettings.DefaultTeam, StringComparison.OrdinalIgnoreCase)
                     && !(t.Value.Path ?? "").Contains('{', StringComparison.Ordinal)))
            bundles.Add((ReviewLayerKinds.Team, team, source));

        var watched = new List<ParentSource>();
        foreach (var (kind, name, source) in bundles)
        {
            var root = ReviewBundleLayout.Root(source.Path);
            var resolved = await ReviewSources.ResolveAsync(router, new ReviewSourceSettings
            {
                Name = $"{NamePrefix}{kind}-{Slug(name)}", Host = source.Host, Repo = source.Repo, Path = root, Sha = source.Sha, Ref = source.Ref, Mode = LayerMode,
            }, problems, ct);
            if (resolved is null)
                continue;
            IReadOnlyDictionary<string, string> files;
            try
            {
                files = await ReviewBundleReader.ReadNamedAsync(resolved.Binding.Host, resolved.Binding.Target, resolved.Sha, root,
                    [ReviewBundleLayout.LayerFile, ReviewBundleLayout.LockFile], ct);
            }
            catch (CodeHostException ex)
            {
                problems.Add($"{kind} {name}: {ex.Message}");
                continue;
            }

            foreach (var (parent, pin) in ParentPins(files.GetValueOrDefault(ReviewBundleLayout.LayerFile), files.GetValueOrDefault(ReviewBundleLayout.LockFile),
                         $"{kind} {name}", problems))
            {
                var upstream = parent == ReviewLayerKinds.Org && layers.Org is { } orgSource && kind != ReviewLayerKinds.Org
                    ? pin with { Repo = pin.Repo ?? orgSource.Repo, Path = pin.Path ?? orgSource.Path, Ref = pin.Ref ?? orgSource.Ref }
                    : pin;
                if (string.IsNullOrWhiteSpace(upstream.Repo) || string.IsNullOrWhiteSpace(upstream.Sha) || string.IsNullOrWhiteSpace(upstream.Ref))
                    continue;
                watched.Add(new ParentSource(new ReviewSourceSettings
                {
                    Name = $"{NamePrefix}{kind}-{Slug(name)}-from-{Slug(parent)}", Host = source.Host, Repo = upstream.Repo!, Path = ReviewBundleLayout.Root(upstream.Path),
                    Sha = upstream.Sha, Ref = upstream.Ref, Mode = LayerMode,
                }, kind, name, source, root, resolved.Sha, parent));
            }
        }

        return watched;
    }

    /// <summary>A layer or team name as one URL path segment (<c>acme/payments</c> becomes <c>acme-payments</c>).</summary>
    public static string Slug(string name) =>
        new(name.Trim().ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '-').ToArray());

    /// <summary>The layer's parent pins: <c>layer.yaml</c> <c>pins</c>, with <c>sources.lock</c> <c>parents</c> (what Antiphon last merged) over them.</summary>
    public static IReadOnlyDictionary<string, ReviewBundlePin> ParentPins(string? layerYaml, string? lockText, string label, List<string> problems)
    {
        var pins = new Dictionary<string, ReviewBundlePin>(ReviewBundleLayerFile.Parse(layerYaml, label, problems).Pins, StringComparer.Ordinal);
        foreach (var (parent, locked) in ReviewBundleLock.Parents(lockText))
        {
            pins[parent] = pins.TryGetValue(parent, out var pinned)
                ? new ReviewBundlePin(locked.Repo ?? pinned.Repo, locked.Path ?? pinned.Path, locked.Ref ?? pinned.Ref, locked.Sha ?? pinned.Sha)
                : locked;
        }

        return pins;
    }
}

/// <summary>
/// GitHub #174 point 5: the agent three-way re-merge of a layer's overrides when its upstream moved: base = the parent at the commit
/// the layer was written against, theirs = the parent at the new upstream commit, ours = the layer's files. The proposal (the
/// layer's changed files plus a <c>sources.lock</c> Antiphon writes with the new parent pin and the merge) is a draft on the
/// watched source, as the conversion drafts of #119 are. With no conflict and at least <c>Review:Layers:MergeMinConfidence</c> it is
/// approved without a person (recorded as an accepted pin event by <see cref="Actor"/>); otherwise the gate stays open for a person
/// (<c>POST /api/review-sources/{name}/accept</c> or <c>reject</c>).
/// </summary>
/// <remarks>
/// GitHub #68 (overrides in layer bundles): the merge is drift-triggered per item (<see cref="ReviewLayerMergeInputs"/>): only overrides that
/// are <c>drifted-touched</c> or in <c>conflict</c> against the bundle lock go to the agent, each with its three versions per touched part,
/// the anchor map, the guards and the upstream commit messages; with none, only the lock moves (<see cref="LockRefresh"/>) and no model is
/// called. The agent answers with patches where it can, a rationale per item and a confidence. The gate approves without a person when every
/// item is current or drifted-clean, or when there is no conflict, the confidence is at least the bar, the diff is at most
/// <c>Review:Layers:MergeMaxDiffLines</c> and no guard or locked anchor is touched. Delivery as a pull request is the watcher's.
/// Owner steer 2026-12-08: self-learning by default (no changed-line limit unless one is set), the bar and the limit overridable per layer
/// (<see cref="GateFor"/>), and the draft, the pull request body, the merge commit and the audit record carry the full justification.
/// </remarks>
public static class ReviewLayerReMerge
{
    public const string Method = "agent-remerge";
    public const string AutoApproved = "auto-approved";
    public const string HumanGate = "human";
    public const string Actor = "antiphon:agent-remerge";

    /// <summary>The <c>ReviewSourcePinEvents.DraftOrigin</c> of a re-merge approved without a person.</summary>
    public const string DraftOrigin = "agent-remerge";

    /// <summary>GitHub #68: the merge method of an agent merge (in <c>sources.lock</c> <c>merges</c> and the audit row).</summary>
    public const string AgentMethod = "agent";

    /// <summary>GitHub #68: the merge method when every override is current or drifted-clean: the lock moves, no model is called.</summary>
    public const string LockRefresh = "lock-refresh";

    /// <param name="system">GitHub #177: Antiphon's own defaults below the parent (the effective default workflow, the instance's checks), so
    /// the proposal's lock records the workflow overlay's nodes and the checks patch's fields too; null records the prompts only.</param>
    public static async Task<ReviewSourceDraftDto> DraftAsync(CodeHostRouter router, IReviewLayerMergeAgent agent, ReviewLayerWatch.ParentSource layer,
        ReviewSourceStatusDto status, ReviewLayerSettings settings, TimeProvider time, CancellationToken ct, ReviewLayerSystem? system = null)
    {
        var problems = new List<string>();
        var from = status.PinnedSha ?? layer.Source.Sha!;
        var to = status.UpstreamSha ?? throw new InvalidOperationException($"{layer.Source.Name} has no upstream commit to merge.");
        var parentRoot = ReviewBundleLayout.Root(layer.Source.Path);
        var parent = router.Resolve(layer.Source.Host, layer.Source.Repo, null, null, null);
        var (baseFiles, _) = await ReviewBundleReader.ReadAsync(parent.Host, parent.Target, from, parentRoot, $"{layer.Parent}@{ReviewBundle.Short(from)}", problems, ct);
        var (theirs, _) = await ReviewBundleReader.ReadAsync(parent.Host, parent.Target, to, parentRoot, $"{layer.Parent}@{ReviewBundle.Short(to)}", problems, ct);
        var own = router.Resolve(layer.LayerSource.Host, layer.LayerSource.Repo, null, null, null);
        var (ours, _) = await ReviewBundleReader.ReadAsync(own.Host, own.Target, layer.LayerSha, layer.LayerRoot, $"{layer.LayerKind} {layer.LayerName}", problems, ct);
        var label = $"{layer.LayerKind} {layer.LayerName}";
        var defaults = system ?? ReviewLayerSystem.None;
        // GitHub #68 (owner steer 2026-12-08): the gate's bar and limit for this layer; the narrowest layer that sets one wins. A layer.yaml
        // value out of range is a problem (a conflict), so the gate stays with a person.
        var bar = GateFor(settings, layer, layer.Parent == ReviewLayerLock.SystemParent ? null : theirs.GetValueOrDefault(ReviewBundleLayout.LayerFile),
            ours.GetValueOrDefault(ReviewBundleLayout.LayerFile), problems);

        // GitHub #68 (trigger): every override classed against the bundle lock; only drifted-touched and conflict items need a merge.
        // CARD-2338 S3: a keyed file that does not read, or a part with no old value, makes the comparison incomplete: a problem (a conflict).
        var allItems = ReviewLayerMergeInputs.Items(label, ours, baseFiles, theirs, layer.Parent, defaults, problems);
        var flagged = allItems.Where(i => ReviewDriftStates.Flags(i.State)).ToList();
        // The guards the layer is under: the instance's and the parent bundle's at the new upstream commit.
        var parentBundle = layer.Parent == ReviewLayerLock.SystemParent ? null
            : ReviewLayerMergeInputs.Bundle(layer.Parent, layer.Parent, layer.Source.Host, layer.Source.Repo, parentRoot, to, theirs);
        var layerBundle = ReviewLayerMergeInputs.Bundle(layer.LayerKind, layer.LayerName, layer.LayerSource.Host, layer.LayerSource.Repo, layer.LayerRoot,
            layer.LayerSha, ours);
        var (guards, layerIndex) = ReviewLayerMergeInputs.GuardsOf(settings, parentBundle, layerBundle);

        var request = new ReviewLayerMergeRequest(label, layer.Parent, from, to, baseFiles, theirs, ours, settings.MergeChainFor(layer.LayerSource))
        {
            Items = flagged, Guards = ReviewLayerMergeInputs.Describe(guards, layerIndex), Commits = await CommitsAsync(parent, from, to, ct),
        };
        ReviewLayerMergeProposal proposal;
        string method;
        if (flagged.Count == 0)
        {
            method = LockRefresh;
            proposal = new ReviewLayerMergeProposal(new Dictionary<string, string>(), 1, [],
                allItems.Count == 0
                    ? "The layer overrides nothing the upstream holds; only the lock moves to the new upstream commit."
                    : $"Every override is current or drifted-clean ({allItems.Count} item(s)); no merge is needed and only the lock moves to the new upstream commit.");
        }
        else
        {
            method = AgentMethod;
            proposal = await agent.MergeAsync(request, ct);
        }

        var conflicts = proposal.Conflicts.Concat(problems).ToList();
        var pins = ReviewLayerWatch.ParentPins(ours.GetValueOrDefault(ReviewBundleLayout.LayerFile), ours.GetValueOrDefault(ReviewBundleLayout.LockFile),
            request.Layer, []);
        var parents = new Dictionary<string, ReviewBundlePin>(pins, StringComparer.Ordinal)
        {
            [layer.Parent] = new(layer.Source.Repo, layer.Source.Path, layer.Source.Ref, from),
        };
        var changed = proposal.Files.Where(f => ReviewBundleLayout.InLayout(f.Key) && f.Key != ReviewBundleLayout.LockFile)
            .Where(f => !ours.TryGetValue(f.Key, out var old) || old != f.Value)
            .ToDictionary(f => f.Key, f => f.Value);
        // GitHub #68 (output): the new override is a patch where possible, never a resolved copy of the parent's file.
        foreach (var path in changed.Keys.Where(p => !ours.ContainsKey(p) && theirs.ContainsKey(p) && ReviewLayerMergeInputs.IsCopy(p)).Order(StringComparer.Ordinal))
            conflicts.Add($"{path} is a resolved copy of the parent's file, not a patch: write the change as an anchored patch (prompts/*.patch.md), "
                + "a checks.patch.yaml field or a workflow.yaml overlay operation.");
        // GitHub #176 point 5: the lock records, per anchor the layer's patches name, the hash of that section in the new parent, so
        // a later upstream change to another section is not drift for the patch.
        var merged = new Dictionary<string, string>(ours, StringComparer.Ordinal);
        foreach (var (path, text) in changed)
            merged[path] = text;
        var anchors = ReviewPromptLockHashes.Of(merged, theirs);
        // GitHub #177 point 1: and per item, every override of the merged layer against the new parent: each prompt patch's anchors,
        // the workflow overlay's nodes and the checks patch's fields, with the touched parts' texts as merged (the last merged result).
        // CARD-2338 S3: with the keyed files and whole copies; a proposed keyed file that does not read is a conflict too.
        var (items, texts) = ReviewLayerDrift.Lock(merged, ReviewLayerUpstream.Of(layer.Parent, theirs, defaults), conflicts, label);
        conflicts = conflicts.Distinct(StringComparer.Ordinal).ToList();

        // GitHub #68 (gate): auto-merge only when every item is current or drifted-clean, or with no conflict, enough confidence, a small diff
        // and no guarded part touched.
        var diffLines = ReviewLayerMergeInputs.DiffLines(ours, changed);
        var guardHits = ReviewLayerMergeInputs.GuardHits(guards, layerIndex, ours, changed);
        var reasons = new List<string>();
        if (conflicts.Count > 0)
            reasons.Add($"{conflicts.Count} conflict(s)");
        if (flagged.Count > 0)
        {
            if (proposal.Confidence < bar.MinConfidence)
                reasons.Add($"confidence {Num(proposal.Confidence)} < {Num(bar.MinConfidence)} ({bar.MinConfidenceFrom})");
            if (bar.MaxDiffLines > 0 && diffLines > bar.MaxDiffLines)
                reasons.Add($"the diff is {diffLines} lines, over {bar.MaxDiffLines} ({bar.MaxDiffLinesFrom})");
            if (guardHits.Count > 0)
                reasons.Add($"{guardHits.Count} guarded part(s) touched");
        }

        var auto = reasons.Count == 0;
        var rule = !auto ? null : flagged.Count == 0 ? RuleLockRefresh : RuleConfidentMerge;
        var lockText = ReviewBundleLock.Write(parents, layer.Parent, from, to, method, proposal.Model, proposal.Confidence,
            auto ? "auto" : "pending", anchors, ReviewLayerLock.Parse(ours.GetValueOrDefault(ReviewBundleLayout.LockFile)), items, texts);
        var files = new SortedDictionary<string, string>(changed, StringComparer.Ordinal) { [ReviewBundleLayout.LockFile] = lockText };
        merged[ReviewBundleLayout.LockFile] = lockText;
        var gate = auto ? AutoApproved : HumanGate;
        var reason = !auto ? $"{string.Join("; ", reasons)}: a person decides"
            : flagged.Count == 0 ? "every override is current or drifted-clean: approved without a person"
            : $"no conflicts, confidence {Num(proposal.Confidence)} >= {Num(bar.MinConfidence)}, {diffLines} changed line(s) within the limit "
              + $"({bar.LimitText}) and no guarded part touched: approved without a person";
        var rationale = proposal.Items.GroupBy(r => r.File, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
        var itemDtos = allItems.Select(i => new ReviewLayerMergeItemDto(i.File, i.Kind, i.State, i.Target,
            i.Parts.Where(p => p.State != ReviewLayerItemPart.Same).Select(p => $"{p.Name} {p.State}").ToList(),
            rationale.GetValueOrDefault(i.File)?.Rationale, rationale.GetValueOrDefault(i.File)?.Confidence)).ToList();
        var draft = new ReviewSourceDraftDto(to, "", request.Chain, proposal.Model, proposal.CostUsd,
            time.GetUtcNow().UtcDateTime, Method, proposal.Confidence, conflicts, gate, files)
        {
            MergeMethod = method, Items = itemDtos, GuardHits = guardHits, DiffLines = diffLines, Reasons = reasons, Commits = request.Commits,
            OldHash = ReviewBundle.HashOf(ours), NewHash = ReviewBundle.HashOf(merged),
            FromSha = from, MergeGate = bar, ApprovalRule = rule, PromptVersion = method == LockRefresh ? null : proposal.PromptVersion,
        };
        draft = draft with { Justification = Justify(layer, request, proposal, draft, reason) };
        return draft with { Text = Render(request, draft) };
    }

    /// <summary>GitHub #68 (owner steer 2026-12-08): the approval rule of a re-merge whose every override is current or drifted-clean (the lock moves).</summary>
    public const string RuleLockRefresh = "lock-refresh";

    /// <summary>
    /// GitHub #68 (owner steer 2026-12-08): the approval rule of an agent re-merge with no conflict, confidence at least the bar, changed lines within
    /// the limit (none by default) and no guarded part touched.
    /// </summary>
    public const string RuleConfidentMerge = "confident-merge";

    private static string Num(double value) => value.ToString("0.00", CultureInfo.InvariantCulture);

    /// <summary>
    /// GitHub #68 (owner steer 2026-12-08): the effective gate of one layer's re-merge, broadest first and the narrowest that sets a value winning:
    /// <c>Review:Layers:MergeMinConfidence</c> / <c>MergeMaxDiffLines</c>; for a team under the org, the org bundle's settings
    /// (<c>Review:Layers:Org:*</c>) and the org's <c>layer.yaml</c> <c>merge:</c> at the new upstream commit; then the layer's own bundle
    /// settings (<c>Review:Layers:Org:*</c> or <c>Review:Layers:Teams:&lt;team&gt;:*</c>) and its own <c>layer.yaml</c> <c>merge:</c>. A
    /// <c>layer.yaml</c> value out of range is added to <paramref name="problems"/> and left out.
    /// </summary>
    public static ReviewLayerMergeGateDto GateFor(ReviewLayerSettings settings, ReviewLayerWatch.ParentSource layer, string? parentLayerYaml,
        string? layerYaml, List<string> problems)
    {
        var confidence = settings.MergeMinConfidence;
        var confidenceFrom = $"{ReviewLayerSettings.SectionName}:MergeMinConfidence";
        var lines = settings.MergeMaxDiffLines;
        var linesFrom = $"{ReviewLayerSettings.SectionName}:MergeMaxDiffLines";
        var orgKey = $"{ReviewLayerSettings.SectionName}:Org";
        if (layer.LayerKind == ReviewLayerKinds.Org)
        {
            Bundle(layer.LayerSource, orgKey);
            File(layerYaml, ReviewLayerKinds.Org);
        }
        else
        {
            if (layer.Parent == ReviewLayerKinds.Org)
            {
                Bundle(settings.Org, orgKey);
                File(parentLayerYaml, ReviewLayerKinds.Org);
            }

            Bundle(layer.LayerSource, $"{ReviewLayerSettings.SectionName}:Teams:{layer.LayerName}");
            File(layerYaml, $"{layer.LayerKind} {layer.LayerName}");
        }

        return new ReviewLayerMergeGateDto(confidence, confidenceFrom, lines, linesFrom);

        void Bundle(ReviewBundleSourceSettings? bundle, string key)
        {
            if (bundle?.MergeMinConfidence is { } c)
                (confidence, confidenceFrom) = (c, $"{key}:MergeMinConfidence");
            if (bundle?.MergeMaxDiffLines is { } l)
                (lines, linesFrom) = (l, $"{key}:MergeMaxDiffLines");
        }

        void File(string? yaml, string owner)
        {
            var merge = ReviewLayerMergeOverrides.Of(yaml, owner, problems);
            if (merge.MinConfidence is { } c)
                (confidence, confidenceFrom) = (c, $"{owner} {ReviewBundleLayout.LayerFile} merge.minConfidence");
            if (merge.MaxDiffLines is { } l)
                (lines, linesFrom) = (l, $"{owner} {ReviewBundleLayout.LayerFile} merge.maxDiffLines");
        }
    }

    /// <summary>GitHub #68 (owner steer 2026-12-08): the one-line summary that heads the justification.</summary>
    public static string SummaryLine(string layerLabel, string parent, ReviewSourceDraftDto draft)
    {
        var gate = draft.MergeGate;
        var head = draft.ApprovalRule is { } rule ? $"Auto-approved (rule {rule})" : $"Held for a person ({string.Join("; ", draft.Reasons ?? [])})";
        var what = draft.MergeMethod == LockRefresh
            ? "every override is current or drifted-clean, only the lock moves (no model call)"
            : $"{draft.Items?.Count(i => ReviewDriftStates.Flags(i.State)) ?? 0} item(s) merged by the agent at confidence {Num(draft.Confidence ?? 0)}"
              + (gate is null ? "" : $" (bar {Num(gate.MinConfidence)})")
              + $", {draft.DiffLines ?? 0} changed line(s) (limit: {gate?.LimitText ?? "no limit"})"
              + $", {draft.GuardHits?.Count ?? 0} guarded part(s) touched, {draft.Conflicts?.Count ?? 0} conflict(s)";
        return $"{head}: {layerLabel} re-merged onto {parent} {ReviewBundle.Short(draft.FromSha ?? "")} -> {ReviewBundle.Short(draft.UpstreamSha)}; {what}.";
    }

    /// <summary>
    /// GitHub #68 (owner steer 2026-12-08): the re-merge's justification as Markdown, enough to justify it later without Antiphon: a summary line,
    /// then the upstream range and its commit messages, the approval and its rule, the method, chain, model and prompt version, the confidence and
    /// the bar, the changed lines and the limit (each with the layer that set it), the guards checked and touched, the conflicts, the layer
    /// hashes, and per item its drift state and rationale. Shared by the draft, the pull request body and the merge commit message.
    /// </summary>
    private static string Justify(ReviewLayerWatch.ParentSource layer, ReviewLayerMergeRequest request, ReviewLayerMergeProposal proposal,
        ReviewSourceDraftDto draft, string reason)
    {
        var gate = draft.MergeGate!;
        var text = new StringBuilder()
            .AppendLine(SummaryLine(request.Layer, request.Parent, draft));
        if (proposal.Summary.Trim() is { Length: > 0 } summary)
            text.AppendLine().AppendLine(summary);
        text.AppendLine().AppendLine("## Justification")
            .Append("- Upstream: ").Append(request.Parent).Append(" `").Append(layer.Source.Repo).Append(ReviewBundleLayout.Root(layer.Source.Path) is { Length: > 0 } p ? "/" + p : "")
            .Append('`').Append(string.IsNullOrWhiteSpace(layer.Source.Ref) ? "" : $" ({layer.Source.Ref.Trim()})")
            .Append(": `").Append(request.FromSha).Append("` -> `").Append(request.ToSha).AppendLine("`")
            .Append("- Layer: ").Append(request.Layer).Append(" `").Append(layer.LayerSource.Repo).Append(layer.LayerRoot.Length == 0 ? "" : "/" + layer.LayerRoot)
            .Append("` at `").Append(layer.LayerSha).AppendLine("`")
            .Append("- Approval: ").AppendLine(draft.ApprovalRule is { } rule
                ? $"auto-approved by `{Actor}` under rule `{rule}`: {reason}"
                : $"held for a person: {reason}")
            .Append("- Method: `").Append(draft.MergeMethod).Append('`')
            .AppendLine(draft.MergeMethod == LockRefresh
                ? $"; no model was called (chain `{request.Chain}` not needed)"
                : $"; chain `{request.Chain}`, model `{draft.Model ?? "unknown"}`, prompt version `{draft.PromptVersion ?? "unknown"}`")
            .Append("- Confidence: ").Append(Num(proposal.Confidence)).Append(", bar ").Append(Num(gate.MinConfidence))
            .Append(" (set by ").Append(gate.MinConfidenceFrom).AppendLine(")")
            .Append("- Changed lines: ").Append(draft.DiffLines ?? 0).Append(", limit ").Append(gate.LimitText)
            .Append(" (set by ").Append(gate.MaxDiffLinesFrom).AppendLine(")")
            .Append("- Guards: ").Append(request.Guards.Count).Append(" checked, ")
            .AppendLine(draft.GuardHits is { Count: > 0 } touched ? $"{touched.Count} touched" : "none touched")
            .Append("- Conflicts: ").AppendLine(draft.Conflicts is { Count: > 0 } c ? c.Count.ToString(CultureInfo.InvariantCulture) : "none")
            .Append("- Layer hash: `").Append(draft.OldHash).Append("` -> `").Append(draft.NewHash).AppendLine("`");

        if (draft.Items is { Count: > 0 } items)
        {
            text.AppendLine().AppendLine("## Items (drift state and rationale)");
            foreach (var item in items)
            {
                text.Append("- `").Append(item.File).Append('`').Append(item.Target is null ? "" : $" ({item.Target})").Append(": ").Append(item.State)
                    .Append(item.Parts.Count == 0 ? "" : $" [{string.Join(", ", item.Parts)}]");
                if (item.Rationale is { Length: > 0 } why)
                    text.Append(" - ").Append(why.Trim()).Append(item.Confidence is { } ic ? $" (confidence {Num(ic)})" : "");
                else if (ReviewDriftStates.Flags(item.State))
                    text.Append(" - (no rationale given)");
                else
                    text.Append(" - no merge needed");
                text.AppendLine();
            }
        }

        text.AppendLine().AppendLine("## Guards checked");
        if (request.Guards.Count == 0)
            text.AppendLine("- (none: the layer is under no guard)");
        foreach (var guard in request.Guards.Take(50))
            text.Append("- ").AppendLine(guard);
        if (request.Guards.Count > 50)
            text.Append("- ... and ").Append(request.Guards.Count - 50).AppendLine(" more");
        if (draft.GuardHits is not { Count: > 0 })
            text.AppendLine().AppendLine(request.Guards.Count == 0 ? "No guard applies, so none is touched." : "None of them is touched.");
        text.AppendLine();

        if (draft.GuardHits is { Count: > 0 } hits)
        {
            text.AppendLine("## Guarded parts touched");
            foreach (var hit in hits)
                text.Append("- ").AppendLine(hit);
            text.AppendLine();
        }

        if (draft.Conflicts is { Count: > 0 } conflicts)
        {
            text.AppendLine("## Conflicts");
            foreach (var conflict in conflicts)
                text.Append("- ").AppendLine(conflict);
            text.AppendLine();
        }

        text.Append("## Upstream commits (").Append(ReviewBundle.Short(request.FromSha)).Append("..").Append(ReviewBundle.Short(request.ToSha)).AppendLine(")");
        if (request.Commits.Count == 0)
            text.AppendLine("- (the code host did not list them)");
        foreach (var commit in request.Commits)
            text.Append("- ").AppendLine(commit);
        return text.ToString().TrimEnd() + "\n";
    }

    /// <summary>GitHub #68: the upstream commit messages of the range (first lines, oldest first, at most 50); none when the host cannot list them.</summary>
    private static async Task<IReadOnlyList<string>> CommitsAsync(CodeHostBinding parent, string from, string to, CancellationToken ct)
    {
        try
        {
            var commits = await parent.Host.ListCommitsAsync(parent.Target, from, to, ct);
            return commits is null ? [] : commits.Take(50)
                .Select(c => $"{ReviewBundle.Short(c.Sha)} {c.Message.ReplaceLineEndings("\n").Split('\n')[0].Trim()}").ToList();
        }
        catch (CodeHostException)
        {
            return [];
        }
    }

    /// <summary>
    /// The proposal as Markdown for the gate, the pull request and the pin history: the justification (a summary line first, then why, the items,
    /// the guards, the conflicts, the upstream commits), then each proposed file in full.
    /// </summary>
    private static string Render(ReviewLayerMergeRequest request, ReviewSourceDraftDto draft)
    {
        var text = new StringBuilder()
            .Append("# Re-merge of ").Append(request.Layer).Append(" onto ").Append(request.Parent).Append(' ')
            .Append(ReviewBundle.Short(request.FromSha)).Append(" -> ").AppendLine(ReviewBundle.Short(request.ToSha))
            .AppendLine().Append(draft.Justification);

        var files = draft.Files ?? new Dictionary<string, string>();
        text.AppendLine().AppendLine("## Proposed files (for the bundle repo)");
        foreach (var (path, body) in files)
            text.AppendLine().Append("### ").AppendLine(path).AppendLine("````").AppendLine(body.TrimEnd()).AppendLine("````");
        var rendered = text.ToString();
        return rendered.Length <= ReviewSourceDrafts.MaxDraftChars ? rendered : rendered[..ReviewSourceDrafts.MaxDraftChars] + "\n[draft truncated]";
    }
}

/// <summary>
/// GitHub #68: a re-merge proposal as a pull request on the bundle's repo (the team repo, or the shared repo with the bundle's folder): one per
/// bundle per upstream move (its title names both, so a second pass finds the open one), the proposed files under the bundle's folder, the
/// proposal as the body with how to gather eval evidence, and the merge labels.
/// </summary>
public static class ReviewLayerMergePullRequests
{
    public static string Title(ReviewLayerWatch.ParentSource layer, string toSha) =>
        $"Review layer re-merge: {layer.LayerKind} {layer.LayerName} onto {layer.Parent} {ReviewBundle.Short(toSha)}";

    public static string Branch(ReviewLayerWatch.ParentSource layer, string toSha) =>
        $"antiphon/layer-merge-{ReviewLayerWatch.Slug($"{layer.LayerKind}-{layer.LayerName}")}-{ReviewBundle.Short(toSha)}";

    /// <summary>The repo path of a file inside the bundle's folder.</summary>
    public static string RepoPath(string root, string relative) => root.Length == 0 ? relative : $"{root.TrimEnd('/')}/{relative}";

    /// <param name="evidenceSuite">GitHub #165 follow-up: the suite Antiphon compares the layer at this branch with the current pin on
    /// (<c>Review:Layers:MergeEvidence</c>); null: the body says how to gather the evidence by hand.</param>
    public static CodeHostPullRequestDraft Draft(ReviewLayerWatch.ParentSource layer, ReviewSourceDraftDto draft, string title, IReadOnlyList<string> labels,
        string? evidenceSuite = null)
    {
        var branch = Branch(layer, draft.UpstreamSha);
        var files = (draft.Files ?? new Dictionary<string, string>()).ToDictionary(f => RepoPath(layer.LayerRoot, f.Key), f => f.Value, StringComparer.Ordinal);
        var candidate = JsonSerializer.Serialize(new { bundles = new[] { new { layer = layer.LayerKind, name = layer.LayerKind == ReviewLayerKinds.Org ? null : layer.LayerName, @ref = branch } } });
        var text = new StringBuilder(draft.Text.TrimEnd())
            .AppendLine().AppendLine().AppendLine("---")
            .Append("Opened by Antiphon (`").Append(layer.Source.Name).Append("`). ")
            .AppendLine(draft.Gate == ReviewLayerReMerge.AutoApproved
                ? evidenceSuite is null ? "The gate passed, so Antiphon merges it." : "The gate passed, so Antiphon merges it once the eval evidence below shows no regression."
                : "A person approves it: merge it here, or accept the upstream commit with `POST /api/review-sources/" + layer.Source.Name + "/accept` (which merges it).")
            .AppendLine();
        if (evidenceSuite is null)
            text.Append("Evidence (optional): run an eval suite with a variant pointing this layer at the branch, `").Append(candidate)
                .AppendLine("`, and once without it, then compare the two (`GET /api/review-evals/compare`, or `POST /api/review-evals/layer-candidates` for both).");
        else
            text.Append("Evidence: Antiphon replays the suite `").Append(evidenceSuite).Append("` with a variant pointing this layer at this branch (`")
                .Append(candidate).AppendLine("`) and at the current pin, and posts the comparison here.");
        var body = text.ToString();
        return new CodeHostPullRequestDraft(branch, string.IsNullOrWhiteSpace(layer.LayerSource.Ref) ? null : layer.LayerSource.Ref.Trim(), title,
            Cap(body), files, Cap($"{CommitSubject(layer, draft.UpstreamSha)}\n\n{draft.Justification}".TrimEnd() + "\n"), labels);
    }

    /// <summary>The subject line of the re-merge's commits.</summary>
    public static string CommitSubject(ReviewLayerWatch.ParentSource layer, string toSha) =>
        $"review layers: re-merge {layer.LayerKind} {layer.LayerName} onto {layer.Parent} {ReviewBundle.Short(toSha)}";

    /// <summary>
    /// GitHub #68 (owner steer 2026-12-08): the merge commit of a re-merge pull request in the bundle repo: the subject, then the justification
    /// (summary line first), the eval evidence when there is any, and who or what approved it, so the commit justifies itself without Antiphon.
    /// </summary>
    /// <param name="approvedBy">Who approved it: <see cref="ReviewLayerReMerge.Actor"/> for the gate, else the person's login.</param>
    public static CodeHostMergeCommit MergeCommit(ReviewLayerWatch.ParentSource layer, ReviewSourceDraftDto draft, string approvedBy)
    {
        var text = new StringBuilder(draft.Justification?.TrimEnd() ?? "").AppendLine().AppendLine();
        text.AppendLine("## Eval evidence");
        if (draft.Evidence is { } evidence)
        {
            text.Append("- Suite `").Append(evidence.Suite).Append("`: ").Append(evidence.Decision ?? evidence.State)
                .Append(evidence.BaselineEvalId is { } b ? $" (current pin eval {b}, candidate eval {evidence.CandidateEvalId})" : "").AppendLine();
            if (evidence.Summary is { Length: > 0 } summary)
                text.Append("- ").AppendLine(summary.Trim());
            foreach (var why in evidence.Reasons ?? [])
                text.Append("- ").AppendLine(why);
            if (evidence.Problem is { Length: > 0 } problem)
                text.Append("- Problem: ").AppendLine(problem);
        }
        else
        {
            text.AppendLine("- None was gathered (Review:Layers:MergeEvidence is off).");
        }

        text.AppendLine().AppendLine("## Approved by")
            .AppendLine(approvedBy == ReviewLayerReMerge.Actor && draft.ApprovalRule is { } rule
                ? $"- {approvedBy}: the gate auto-approved it under rule `{rule}`" + (draft.Evidence is { Decision: { } decision } ? $" and the eval evidence ({decision})" : "")
                : $"- {approvedBy}: a person accepted it (POST /api/review-sources/{layer.Source.Name}/accept)");
        if (draft.PullRequestUrl is { } url)
            text.Append("- Pull request: ").AppendLine(url);
        var title = CommitSubject(layer, draft.UpstreamSha) + (draft.PullRequestNumber is { } n ? $" (#{n})" : "");
        return new CodeHostMergeCommit(title, Cap(text.ToString().TrimEnd() + "\n"));
    }

    private static string Cap(string text) => text.Length <= 60_000 ? text : text[..60_000] + "\n[truncated]";
}

/// <summary>
/// GitHub #174: the default re-merge agent: one call to the completion chain <c>Review:Layers:MergeChain</c> (by default
/// <c>completions-deep</c>, the top tier; GitHub #68: a bundle's own <c>MergeChain</c> wins) with the items to merge (three versions per
/// touched part), the guards, the upstream commits and the three file sets, answered with a JSON proposal (files, a rationale per item, a
/// confidence). With no such chain configured the proposal is empty with a conflict saying so, so the gate stays with a person.
/// </summary>
public sealed class CompletionReviewLayerMergeAgent(CompletionChain completions) : IReviewLayerMergeAgent
{
    public const int MaxInputChars = 60_000;

    public const string Guidance = """
        You maintain one layer of an Antiphon review engine's layered configuration (a bundle: layer.yaml, policy.yaml, workflow.yaml
        overlay, models.yaml, checks/*.md, checks.patch.yaml, prompts/*.md). The layer overrides its parent layer. The parent moved
        upstream. Do a three-way merge: "base" is the parent at the commit the layer was written against, "theirs" is the parent at the
        new commit, "ours" is the layer's own files. Keep every intent of the layer's overrides; carry them onto the new parent: keep
        check ids, patch only checks that still exist, keep workflow overlay anchors (node ids, edges) that still exist, and adapt
        overrides whose anchor was renamed upstream (anchored prompt patches, prompts/*.patch.md, name section anchors such as
        <!-- @section: do-not-flag -->: point them at the renamed anchor). Never copy parent files into the layer unless the layer already copied them.
        Merge only the overrides listed in "items": each is drifted-touched (upstream changed an anchor, node, check field or key the
        override changes) or in conflict (one is gone), with, per touched part, the upstream text at the locked hash, the new upstream
        text, and the override itself. Write each new override as a patch where possible (an anchored prompt patch, a checks.patch.yaml
        field, a workflow.yaml overlay operation), never as a resolved copy of the parent's text. Do not loosen anything "guards" holds
        (locked checks, nodes and anchors, minimum model tiers, policy bounds); if a merge needs to, list it as a conflict. "commits" are
        the upstream commit messages of the range: use them to tell a rename from a removal.
        Answer with one JSON object only, no prose and no code fence:
        {"files": {"<path in the layer>": "<full new text>", ...}, "confidence": <0..1>, "conflicts": ["<an override you could not carry, and why>", ...], "summary": "<what changed upstream and what you did>", "items": [{"file": "<the item's file>", "rationale": "<why this merge>", "confidence": <0..1>}, ...]}
        List in files only the layer files that change, and give one rationale per listed item. A conflict is an override whose anchor is
        gone or whose meaning the upstream change contradicts; say so instead of guessing.
        """;

    public async Task<ReviewLayerMergeProposal> MergeAsync(ReviewLayerMergeRequest request, CancellationToken ct)
    {
        if (!completions.IsConfigured(request.Chain))
            return new ReviewLayerMergeProposal(new Dictionary<string, string>(), 0,
                [$"the merge chain '{request.Chain}' is not configured (Review:Layers:MergeChain, Review:Completions:Chains)"],
                "No merge model is configured; a person merges this layer by hand.");
        var inputs = new List<CompletionInput>
        {
            new("layer", $"{request.Layer} overrides {request.Parent}; the parent moved {request.FromSha} -> {request.ToSha}", "The layer"),
            new("items", Cap(JsonSerializer.Serialize(request.Items, ItemJson)), "The overrides to merge, three versions per touched part (the anchor map)"),
            new("guards", request.Guards.Count == 0 ? "(none)" : string.Join("\n", request.Guards), "The guards the layer is under"),
            new("commits", request.Commits.Count == 0 ? "(not listed)" : string.Join("\n", request.Commits), "The upstream commits of the range"),
            new("base", Dump(request.Base), $"The parent at {request.FromSha}"),
            new("theirs", Dump(request.Theirs), $"The parent at {request.ToSha}"),
            new("ours", Dump(request.Ours), "The layer's own files"),
        };
        var result = await completions.CompleteAsync(request.Chain, new CompletionRequest(Guidance, inputs, "text"), ct);
        return Parse(result.Text) with { Model = result.ServedBy.ResolvedModel, CostUsd = result.CostUsd, PromptVersion = PromptVersion };
    }

    /// <summary>GitHub #68 (justification): the merge prompt's version, <c>layer-merge@</c> and the first 12 hex digits of the SHA-256 of <see cref="Guidance"/>.</summary>
    public static readonly string PromptVersion =
        "layer-merge@" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Guidance.ReplaceLineEndings("\n"))))[..12];

    /// <summary>The agent's JSON answer; an answer that does not read as one is a conflict, never a silent merge.</summary>
    public static ReviewLayerMergeProposal Parse(string text)
    {
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        try
        {
            if (start >= 0 && end > start)
            {
                using var doc = JsonDocument.Parse(text[start..(end + 1)]);
                var root = doc.RootElement;
                var files = new Dictionary<string, string>(StringComparer.Ordinal);
                if (root.TryGetProperty("files", out var fileMap) && fileMap.ValueKind == JsonValueKind.Object)
                {
                    foreach (var file in fileMap.EnumerateObject().Where(f => f.Value.ValueKind == JsonValueKind.String))
                        files[file.Name] = file.Value.GetString()!;
                }

                var confidence = root.TryGetProperty("confidence", out var c) && c.TryGetDouble(out var value) ? Math.Clamp(value, 0, 1) : 0;
                var conflicts = root.TryGetProperty("conflicts", out var list) && list.ValueKind == JsonValueKind.Array
                    ? list.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList()
                    : [];
                var summary = root.TryGetProperty("summary", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString()! : "";
                // GitHub #68: a rationale (and confidence) per merged item.
                var items = root.TryGetProperty("items", out var itemList) && itemList.ValueKind == JsonValueKind.Array
                    ? itemList.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object
                            && e.TryGetProperty("file", out var f) && f.ValueKind == JsonValueKind.String)
                        .Select(e => new ReviewLayerMergeRationale(e.GetProperty("file").GetString()!,
                            e.TryGetProperty("rationale", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString()! : "",
                            e.TryGetProperty("confidence", out var ic) && ic.TryGetDouble(out var iv) ? (double?)Math.Clamp(iv, 0, 1) : null))
                        .ToList()
                    : [];
                return new ReviewLayerMergeProposal(files, confidence, conflicts, summary) { Items = items };
            }
        }
        catch (JsonException)
        {
        }

        return new ReviewLayerMergeProposal(new Dictionary<string, string>(), 0, ["the merge agent's answer is not the JSON proposal asked for"],
            text.Length <= 2_000 ? text : text[..2_000]);
    }

    private static readonly JsonSerializerOptions ItemJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private static string Cap(string text) => text.Length <= MaxInputChars ? text : text[..MaxInputChars] + "\n[truncated]";

    private static string Dump(IReadOnlyDictionary<string, string> files)
    {
        if (files.Count == 0)
            return "(no files)";
        var text = new StringBuilder();
        foreach (var (path, body) in files.OrderBy(f => f.Key, StringComparer.Ordinal))
            text.Append("=== ").AppendLine(path).AppendLine(body.TrimEnd());
        return Cap(text.ToString());
    }
}
