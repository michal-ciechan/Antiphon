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
/// (<c>POST /api/review-sources/{name}/accept</c> or <c>reject</c>). Opening a PR against the bundle repo is left to a later change.
/// </summary>
public static class ReviewLayerReMerge
{
    public const string Method = "agent-remerge";
    public const string AutoApproved = "auto-approved";
    public const string HumanGate = "human";
    public const string Actor = "antiphon:agent-remerge";

    /// <summary>The <c>ReviewSourcePinEvents.DraftOrigin</c> of a re-merge approved without a person.</summary>
    public const string DraftOrigin = "agent-remerge";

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

        var request = new ReviewLayerMergeRequest($"{layer.LayerKind} {layer.LayerName}", layer.Parent, from, to, baseFiles, theirs, ours,
            settings.EffectiveMergeChain);
        var proposal = await agent.MergeAsync(request, ct);
        var conflicts = proposal.Conflicts.Concat(problems).ToList();
        var auto = conflicts.Count == 0 && proposal.Confidence >= settings.MergeMinConfidence;
        var pins = ReviewLayerWatch.ParentPins(ours.GetValueOrDefault(ReviewBundleLayout.LayerFile), ours.GetValueOrDefault(ReviewBundleLayout.LockFile),
            request.Layer, []);
        var parents = new Dictionary<string, ReviewBundlePin>(pins, StringComparer.Ordinal)
        {
            [layer.Parent] = new(layer.Source.Repo, layer.Source.Path, layer.Source.Ref, from),
        };
        var changed = proposal.Files.Where(f => ReviewBundleLayout.InLayout(f.Key) && f.Key != ReviewBundleLayout.LockFile)
            .ToDictionary(f => f.Key, f => f.Value);
        // GitHub #176 point 5: the lock records, per anchor the layer's patches name, the hash of that section in the new parent, so
        // a later upstream change to another section is not drift for the patch.
        var merged = new Dictionary<string, string>(ours, StringComparer.Ordinal);
        foreach (var (path, text) in changed)
            merged[path] = text;
        var anchors = ReviewPromptLockHashes.Of(merged, theirs);
        // GitHub #177 point 1: and per item, every override of the merged layer against the new parent: each prompt patch's anchors,
        // the workflow overlay's nodes and the checks patch's fields, with the touched parts' texts as merged (the last merged result).
        var (items, texts) = ReviewLayerDrift.Lock(merged, ReviewLayerUpstream.Of(layer.Parent, theirs, system ?? ReviewLayerSystem.None));
        var files = new SortedDictionary<string, string>(changed, StringComparer.Ordinal)
        {
            [ReviewBundleLayout.LockFile] = ReviewBundleLock.Write(parents, layer.Parent, from, to, "agent", proposal.Model, proposal.Confidence,
                auto ? "auto" : "pending", anchors, ReviewLayerLock.Parse(ours.GetValueOrDefault(ReviewBundleLayout.LockFile)), items, texts),
        };
        var gate = auto ? AutoApproved : HumanGate;
        var reason = auto
            ? $"no conflicts and confidence {proposal.Confidence:0.00} >= {settings.MergeMinConfidence:0.00}: approved without a person"
            : conflicts.Count > 0 ? $"{conflicts.Count} conflict(s): a person decides"
            : $"confidence {proposal.Confidence:0.00} < {settings.MergeMinConfidence:0.00}: a person decides";
        return new ReviewSourceDraftDto(to, Render(request, proposal, conflicts, files, reason), request.Chain, proposal.Model, proposal.CostUsd,
            time.GetUtcNow().UtcDateTime, Method, proposal.Confidence, conflicts, gate, files);
    }

    /// <summary>The proposal as Markdown for the gate and the pin history: why, the conflicts, and each proposed file in full.</summary>
    private static string Render(ReviewLayerMergeRequest request, ReviewLayerMergeProposal proposal, IReadOnlyList<string> conflicts,
        IReadOnlyDictionary<string, string> files, string reason)
    {
        var text = new StringBuilder()
            .Append("# Re-merge of ").Append(request.Layer).Append(" onto ").Append(request.Parent).Append(' ')
            .Append(ReviewBundle.Short(request.FromSha)).Append(" -> ").AppendLine(ReviewBundle.Short(request.ToSha))
            .AppendLine().Append("Gate: ").AppendLine(reason)
            .AppendLine().AppendLine(proposal.Summary.Trim());
        if (conflicts.Count > 0)
        {
            text.AppendLine().AppendLine("## Conflicts");
            foreach (var conflict in conflicts)
                text.Append("- ").AppendLine(conflict);
        }

        text.AppendLine().AppendLine("## Proposed files (for the bundle repo)");
        foreach (var (path, body) in files)
            text.AppendLine().Append("### ").AppendLine(path).AppendLine("````").AppendLine(body.TrimEnd()).AppendLine("````");
        var rendered = text.ToString();
        return rendered.Length <= ReviewSourceDrafts.MaxDraftChars ? rendered : rendered[..ReviewSourceDrafts.MaxDraftChars] + "\n[draft truncated]";
    }
}

/// <summary>
/// GitHub #174: the default re-merge agent: one call to the completion chain <c>Review:Layers:MergeChain</c> (by default
/// <c>completions-deep</c>, the top tier) with the three file sets, answered with a JSON proposal. With no such chain configured the
/// proposal is empty with a conflict saying so, so the gate stays with a person.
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
        Answer with one JSON object only, no prose and no code fence:
        {"files": {"<path in the layer>": "<full new text>", ...}, "confidence": <0..1>, "conflicts": ["<an override you could not carry, and why>", ...], "summary": "<what changed upstream and what you did>"}
        List in files only the layer files that change. A conflict is an override whose anchor is gone or whose meaning the upstream
        change contradicts; say so instead of guessing.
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
                return new ReviewLayerMergeProposal(files, confidence, conflicts, summary);
            }
        }
        catch (JsonException)
        {
        }

        return new ReviewLayerMergeProposal(new Dictionary<string, string>(), 0, ["the merge agent's answer is not the JSON proposal asked for"],
            text.Length <= 2_000 ? text : text[..2_000]);
    }

    private static string Dump(IReadOnlyDictionary<string, string> files)
    {
        if (files.Count == 0)
            return "(no files)";
        var text = new StringBuilder();
        foreach (var (path, body) in files.OrderBy(f => f.Key, StringComparer.Ordinal))
            text.Append("=== ").AppendLine(path).AppendLine(body.TrimEnd());
        var dump = text.ToString();
        return dump.Length <= MaxInputChars ? dump : dump[..MaxInputChars] + "\n[truncated]";
    }
}
