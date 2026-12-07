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

        // GitHub #68 (trigger): every override classed against the bundle lock; only drifted-touched and conflict items need a merge.
        var allItems = ReviewLayerMergeInputs.Items(label, ours, baseFiles, theirs, layer.Parent, defaults);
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
        var (items, texts) = ReviewLayerDrift.Lock(merged, ReviewLayerUpstream.Of(layer.Parent, theirs, defaults));

        // GitHub #68 (gate): auto-merge only when every item is current or drifted-clean, or with no conflict, enough confidence, a small diff
        // and no guarded part touched.
        var diffLines = ReviewLayerMergeInputs.DiffLines(ours, changed);
        var guardHits = ReviewLayerMergeInputs.GuardHits(guards, layerIndex, ours, changed);
        var reasons = new List<string>();
        if (conflicts.Count > 0)
            reasons.Add($"{conflicts.Count} conflict(s)");
        if (flagged.Count > 0)
        {
            if (proposal.Confidence < settings.MergeMinConfidence)
                reasons.Add($"confidence {proposal.Confidence:0.00} < {settings.MergeMinConfidence:0.00}");
            if (settings.MergeMaxDiffLines > 0 && diffLines > settings.MergeMaxDiffLines)
                reasons.Add($"the diff is {diffLines} lines, over {settings.MergeMaxDiffLines} (Review:Layers:MergeMaxDiffLines)");
            if (guardHits.Count > 0)
                reasons.Add($"{guardHits.Count} guarded part(s) touched");
        }

        var auto = reasons.Count == 0;
        var lockText = ReviewBundleLock.Write(parents, layer.Parent, from, to, method, proposal.Model, proposal.Confidence,
            auto ? "auto" : "pending", anchors, ReviewLayerLock.Parse(ours.GetValueOrDefault(ReviewBundleLayout.LockFile)), items, texts);
        var files = new SortedDictionary<string, string>(changed, StringComparer.Ordinal) { [ReviewBundleLayout.LockFile] = lockText };
        merged[ReviewBundleLayout.LockFile] = lockText;
        var gate = auto ? AutoApproved : HumanGate;
        var reason = !auto ? $"{string.Join("; ", reasons)}: a person decides"
            : flagged.Count == 0 ? "every override is current or drifted-clean: approved without a person"
            : $"no conflicts, confidence {proposal.Confidence:0.00} >= {settings.MergeMinConfidence:0.00}, {diffLines} changed line(s) and no guarded part touched: "
              + "approved without a person";
        var rationale = proposal.Items.GroupBy(r => r.File, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
        var itemDtos = allItems.Select(i => new ReviewLayerMergeItemDto(i.File, i.Kind, i.State, i.Target,
            i.Parts.Where(p => p.State != ReviewLayerItemPart.Same).Select(p => $"{p.Name} {p.State}").ToList(),
            rationale.GetValueOrDefault(i.File)?.Rationale, rationale.GetValueOrDefault(i.File)?.Confidence)).ToList();
        var draft = new ReviewSourceDraftDto(to, "", request.Chain, proposal.Model, proposal.CostUsd,
            time.GetUtcNow().UtcDateTime, Method, proposal.Confidence, conflicts, gate, files)
        {
            MergeMethod = method, Items = itemDtos, GuardHits = guardHits, DiffLines = diffLines, Reasons = reasons, Commits = request.Commits,
            OldHash = ReviewBundle.HashOf(ours), NewHash = ReviewBundle.HashOf(merged),
        };
        return draft with { Text = Render(request, proposal, draft, reason) };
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

    /// <summary>The proposal as Markdown for the gate, the pull request and the pin history: why, the items, the conflicts, and each proposed file in full.</summary>
    private static string Render(ReviewLayerMergeRequest request, ReviewLayerMergeProposal proposal, ReviewSourceDraftDto draft, string reason)
    {
        var text = new StringBuilder()
            .Append("# Re-merge of ").Append(request.Layer).Append(" onto ").Append(request.Parent).Append(' ')
            .Append(ReviewBundle.Short(request.FromSha)).Append(" -> ").AppendLine(ReviewBundle.Short(request.ToSha))
            .AppendLine().Append("Gate: ").AppendLine(reason)
            .AppendLine().Append("Method: ").Append(draft.MergeMethod).Append(", chain ").Append(request.Chain)
            .Append(draft.Model is { } model ? $", model {model}" : "").Append($", confidence {proposal.Confidence:0.00}")
            .AppendLine($", {draft.DiffLines} changed line(s)")
            .AppendLine().AppendLine(proposal.Summary.Trim());
        if (draft.Items is { Count: > 0 } items)
        {
            text.AppendLine().AppendLine("## Items");
            foreach (var item in items)
            {
                text.Append("- `").Append(item.File).Append('`').Append(item.Target is null ? "" : $" ({item.Target})").Append(": ").Append(item.State)
                    .Append(item.Parts.Count == 0 ? "" : $" [{string.Join(", ", item.Parts)}]");
                if (item.Rationale is { Length: > 0 } why)
                    text.Append(" - ").Append(why.Trim()).Append(item.Confidence is { } c ? $" (confidence {c:0.00})" : "");
                text.AppendLine();
            }
        }

        if (draft.GuardHits is { Count: > 0 } hits)
        {
            text.AppendLine().AppendLine("## Guarded parts touched");
            foreach (var hit in hits)
                text.Append("- ").AppendLine(hit);
        }

        if (draft.Conflicts is { Count: > 0 } conflicts)
        {
            text.AppendLine().AppendLine("## Conflicts");
            foreach (var conflict in conflicts)
                text.Append("- ").AppendLine(conflict);
        }

        if (request.Commits.Count > 0)
        {
            text.AppendLine().AppendLine("## Upstream commits");
            foreach (var commit in request.Commits)
                text.Append("- ").AppendLine(commit);
        }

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
            body.Length <= 60_000 ? body : body[..60_000] + "\n[truncated]", files,
            $"review layers: re-merge {layer.LayerKind} {layer.LayerName} onto {layer.Parent} {ReviewBundle.Short(draft.UpstreamSha)}", labels);
    }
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
        return Parse(result.Text) with { Model = result.ServedBy.ResolvedModel, CostUsd = result.CostUsd };
    }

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
