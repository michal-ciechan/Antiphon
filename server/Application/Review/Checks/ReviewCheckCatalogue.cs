using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review.Checks;

/// <summary>The checks a run selects from, where they came from, and the files that did not parse.</summary>
public sealed record ReviewCheckSet(IReadOnlyList<ReviewCheck> Checks, string Sources, IReadOnlyList<string> Problems)
{
    /// <summary>GitHub #176: each check the layers patched by anchor, as resolved (provenance and patch records); empty for none.</summary>
    public IReadOnlyList<Layers.ReviewPromptStampEntry> Prompts { get; init; } = [];

    /// <summary>GitHub #177: each layer's <c>checks.patch.yaml</c> lock state against the checks below it, and what the catalogue did; empty for none.</summary>
    public IReadOnlyList<Layers.ReviewLayerItemState> LayerItems { get; init; } = [];

    /// <summary>GitHub #179: each change to a check a guard refused (a locked check disabled, replaced or weakened), with the guard and layers.</summary>
    public IReadOnlyList<Layers.ReviewGuardDecision> Guards { get; init; } = [];
}

/// <summary>
/// Loads the check catalogue (design 9, 10): the instance folder (<c>Review:InstanceChecksPath</c>),
/// then the repo's <c>.antiphon/review/checks/</c> at the base SHA through the code host when it can
/// read files (D-8: never the head's). Layers (GitHub #73): the built-in seeds (with Review:IncludeSeeds, the default,
/// else only when there are no other checks), then instance checks, then repo checks, each replacing a check below it
/// with the same id. A file that does not parse is skipped and reported.
/// </summary>
public sealed class ReviewCheckCatalogue(IOptions<ReviewSettings> settings, ILogger<ReviewCheckCatalogue> logger, CodeHostRouter? router = null,
    Interfaces.IReviewSourcePinStore? pins = null, ReviewSourceWatcher? watcher = null,
    ReviewConfigEvents? configEvents = null, IOptions<ReviewPolicySettings>? policy = null)
{
    public const string RepoChecksDirectory = ".antiphon/review/checks";
    public const string SeedResourcePrefix = "Antiphon.Server.Review.Checks.Seed/";

    /// <param name="instanceChecksPath">GitHub #165: a run's own instance checks folder, read in place of <c>Review:InstanceChecksPath</c>.</param>
    /// <param name="bundles">GitHub #174: the run's layer bundles in layer order (org, team, facets, repo); none keeps today's layers exactly.</param>
    /// <param name="observe">GitHub #178: false for an effective-configuration view or preview, which reads the catalogue without
    /// reporting a catalogue change (no run used it).</param>
    public async Task<ReviewCheckSet> LoadAsync(CodeHostBinding binding, string baseSha, CancellationToken ct, string? instanceChecksPath = null,
        IReadOnlyList<Layers.ReviewBundle>? bundles = null, bool observe = true)
    {
        var problems = new List<string>();
        var instance = LoadInstance(problems, instanceChecksPath);

        var repo = new List<ReviewCheck>();
        // GitHub #178: a preview without a base SHA has no repo layer (a run always has one).
        if (binding.Host.Capabilities.CanReadFiles && baseSha.Length > 0)
        {
            var paths = await binding.Host.ListFilesAsync(binding.Target, baseSha, RepoChecksDirectory, ct);
            foreach (var path in paths.Where(p => p.EndsWith(".md", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal))
            {
                var text = await binding.Host.ReadFileAsync(binding.Target, baseSha, path, ct);
                if (text is null)
                    continue;
                var relative = path[(RepoChecksDirectory.Length + 1)..];
                if (Add(ReviewCheckParser.Parse(text, path, CategoryOf(relative)), problems) is { } check)
                    repo.Add(check);
            }
        }

        // GitHub #67: checks from pinned external sources, a layer between the seeds and the instance.
        var configured = settings.Value.Sources;
        var effective = pins is not null && configured.Count > 0 ? await ReviewSourcePins.EffectiveAsync(pins, configured, ct) : null;
        var external = router is not null && configured.Count > 0
            ? await ReviewSources.LoadChecksAsync(router, configured, problems, Add, ct, effective)
            : [];
        // GitHub #174: each layer bundle's checks (new or replacing by id) and checks.patch.yaml, between the instance and the repo;
        // the repo bundle's patch applies last, over the repo's own checks.
        // GitHub #176: and each bundle's anchored patches of a check's text (check:<id>), after that layer's checks and patch file.
        var prompts = bundles is { Count: > 0 } ? Layers.ReviewPromptPatchSet.From(bundles, settings.Value.Layers) : null;
        // GitHub #179: the guards of the instance and every layer; a lower layer cannot disable, replace or weaken a locked check.
        var guards = Layers.ReviewGuardSet.From(settings.Value.Layers, bundles ?? []);
        var bundleLayers = BundleLayers(bundles ?? [], problems, prompts);
        var pathLayers = PathLayers(bundles ?? [], problems, prompts);
        var repoBundle = bundles?.FirstOrDefault(b => b.Kind == Layers.ReviewLayerKinds.Repo);
        var repoPatch = repoBundle is not null
            ? Layers.ReviewChecksPatch.Parse(repoBundle.File(Layers.ReviewBundleLayout.ChecksPatchFile), repoBundle.Label, problems)
            : null;
        var includeSeeds = settings.Value.IncludeSeeds;
        var seeds = includeSeeds || instance.Count + repo.Count + external.Count + bundleLayers.Sum(l => l.Checks.Count) + pathLayers.Sum(l => l.Checks.Count) == 0 ? LoadSeeds(problems) : [];
        // GitHub #179 point 4: with layers or guards configured, the built-in layer review checks (a change to a bundle's prompts, policy,
        // checks, workflow or guards) join the seeds; their triggers make them candidates only when a PR changes such files.
        if (settings.Value.Layers is { } layered && (layered.IsConfigured || !(layered.Guards ?? new()).IsEmpty))
            seeds = [.. seeds, .. ReviewLayerReviewChecks.Load(problems).Where(c => seeds.All(s => !string.Equals(s.Id, c.Id, StringComparison.OrdinalIgnoreCase)))];
        var checkPatches = prompts is not null && prompts.CheckTargets().Count > 0 ? new CheckPromptPatcher(prompts, repoBundle?.Label) : null;
        // GitHub #177: each layer's checks patch against the checks below it (current, drifted, a check gone).
        var layerItems = new List<Layers.ReviewLayerItemState>();
        var decisions = new List<Layers.ReviewGuardDecision>();
        var (checks, sources) = bundleLayers.Count == 0 && pathLayers.Count == 0 && repoPatch is null && checkPatches is null
            && !guards.Any(Layers.ReviewGuardKinds.Checks)
            ? Layer(seeds, external, instance, repo)
            : Layer(seeds, external, instance, bundleLayers, repo, repoPatch, problems, checkPatches, layerItems, repoBundle?.Lock, guards, decisions,
                repoBundle?.Label ?? (baseSha.Length > 0 ? $"repo@{Layers.ReviewBundle.Short(baseSha)}" : null), pathLayers);
        if (observe && configEvents is { Enabled: true })
        {
            var target = binding.Target;
            var key = "repo:" + (target.Repository?.Key ?? target.Repo.ToLowerInvariant());
            if (problems.Count == 0)
                await configEvents.ObserveAsync(key, "review.checks.catalogue_changed", target.Repo, checks,
                    new { checkIds = checks.Select(check => check.Id), sources, baseSha }, ct);

            var review = settings.Value;
            await configEvents.ObserveAsync("review:instance", "review.settings.changed", null,
                new { policy = policy?.Value, review.IncludeSeeds, review.Owners, review.RunsList, review.WorkflowEditors,
                    review.InstanceChecksPath, review.WorkflowOverlayPath, review.ReviewerInstructionsPath, review.RepoReviewerInstructions,
                    review.TrustContext, review.RepoTrustContext, review.Sources },
                new { sections = new[] { "Review", "Review:Policy" } }, ct);
        }
        return new ReviewCheckSet(WithProvenance(checks, configured, effective, watcher?.Status), sources, problems)
        {
            Prompts = checkPatches?.Entries() ?? [],
            LayerItems = layerItems,
            Guards = decisions,
        };
    }

    /// <summary>
    /// GitHub #153: the catalogue without a repo: the seeds (as <see cref="LoadAsync"/> includes them) and the instance checks,
    /// layered. External sources and repo checks need a code host and are left out. Used to plan reviewer groups.
    /// </summary>
    public ReviewCheckSet LoadLocal()
    {
        var problems = new List<string>();
        var instance = LoadInstance(problems);
        var seeds = settings.Value.IncludeSeeds || instance.Count == 0 ? LoadSeeds(problems) : [];
        var (checks, sources) = Layer(seeds, instance, []);
        return new ReviewCheckSet(checks, sources, problems);
    }

    /// <summary>
    /// GitHub #119: marks each check a source declares in <c>Outputs:Checks</c> with the source and its pin, and with the
    /// upstream commit while the watcher reports the source as moved.
    /// </summary>
    internal static IReadOnlyList<ReviewCheck> WithProvenance(IReadOnlyList<ReviewCheck> checks, IReadOnlyList<ReviewSourceSettings> sources,
        IReadOnlyDictionary<string, string>? pins, IReadOnlyList<ReviewSourceStatusDto>? status)
    {
        if (sources.All(s => s.Outputs.Checks.Count == 0))
            return checks;
        var moved = (status ?? []).Where(s => s.State == "moved" && s.UpstreamSha is not null)
            .ToDictionary(s => s.Name, s => s.UpstreamSha!, StringComparer.Ordinal);
        var derived = ReviewSources.DerivedChecks(sources, pins, moved);
        return checks.Select(c => derived.TryGetValue(c.Id, out var from) ? c with { DerivedFrom = from } : c).ToList();
    }

    /// <summary>
    /// The catalogue in layers (GitHub #73): seeds, then instance checks, then repo checks, each replacing the one below
    /// with the same id. The sources line counts what each layer contributes after the replacements.
    /// </summary>
    internal static (IReadOnlyList<ReviewCheck> Checks, string Sources) Layer(IReadOnlyList<ReviewCheck> seeds, IReadOnlyList<ReviewCheck> instance,
        IReadOnlyList<ReviewCheck> repo) =>
        Layer(seeds, [], instance, repo);

    /// <summary>The layers with external sources (GitHub #67) between the seeds and the instance.</summary>
    internal static (IReadOnlyList<ReviewCheck> Checks, string Sources) Layer(IReadOnlyList<ReviewCheck> seeds, IReadOnlyList<ReviewCheck> external,
        IReadOnlyList<ReviewCheck> instance, IReadOnlyList<ReviewCheck> repo)
    {
        var byId = new Dictionary<string, ReviewCheck>(StringComparer.OrdinalIgnoreCase);
        foreach (var check in seeds.Concat(external).Concat(instance).Concat(repo))
            byId[check.Id] = check;
        var checks = byId.Values.OrderBy(c => c.Id, StringComparer.Ordinal).ToList();
        var sources = string.Join(", ", new[] { ("seed", "built-in seed"), ("instance", "instance"), ("repo", "repo") }
            .Select(l => (Count: checks.Count(c => c.Layer == l.Item1), Label: l.Item2))
            .Where(l => l.Count > 0)
            .Select(l => $"{l.Count} {l.Label}"));
        foreach (var source in checks.Where(c => c.Layer.StartsWith("source ", StringComparison.Ordinal)).GroupBy(c => c.Layer))
            sources += (sources.Length > 0 ? ", " : "") + $"{source.Count()} from {source.Key}";
        return (checks, sources.Length == 0 ? "no checks" : sources);
    }

    /// <summary>GitHub #174: one layer bundle's checks and its <c>checks.patch.yaml</c>, as the catalogue layers them.</summary>
    internal sealed record BundleCheckLayer(string Label, IReadOnlyList<ReviewCheck> Checks, Layers.ReviewChecksPatch? Patch)
    {
        /// <summary>GitHub #177: the bundle's <c>sources.lock</c>, what its checks patch was written against.</summary>
        public Layers.ReviewLayerLock Lock { get; init; } = Layers.ReviewLayerLock.Empty;

        /// <summary>GitHub #179: the bundle's place in the run's bundle list (the guards of the layers before it bind it).</summary>
        public int Index { get; init; }
    }

    /// <summary>GitHub #174: the org, team and facet bundles' checks (source <c>layer:&lt;label&gt;:&lt;path&gt;</c>) and patches, in layer order.</summary>
    internal List<BundleCheckLayer> BundleLayers(IReadOnlyList<Layers.ReviewBundle> bundles, List<string> problems,
        Layers.ReviewPromptPatchSet? prompts = null) =>
        CollectCheckLayers(bundles, problems, prompts, path: false);

    /// <summary>CARD-2337: the path bundles' checks and patches, applied after the repo root.</summary>
    internal List<BundleCheckLayer> PathLayers(IReadOnlyList<Layers.ReviewBundle> bundles, List<string> problems,
        Layers.ReviewPromptPatchSet? prompts = null) =>
        CollectCheckLayers(bundles, problems, prompts, path: true);

    private List<BundleCheckLayer> CollectCheckLayers(IReadOnlyList<Layers.ReviewBundle> bundles, List<string> problems,
        Layers.ReviewPromptPatchSet? prompts, bool path)
    {
        var layers = new List<BundleCheckLayer>();
        for (var index = 0; index < bundles.Count; index++)
        {
            var bundle = bundles[index];
            var include = path
                ? bundle.Kind == Layers.ReviewLayerKinds.Path
                : bundle.Kind is not (Layers.ReviewLayerKinds.Repo or Layers.ReviewLayerKinds.Path);
            if (!include)
                continue;
            var checks = new List<ReviewCheck>();
            foreach (var (relative, text) in bundle.CheckFiles)
            {
                if (Add(ReviewCheckParser.Parse(text, $"{ReviewCheck.BundlePrefix}{bundle.Label}:{relative}", CategoryOf(relative)), problems) is { } check)
                    checks.Add(check);
            }

            var patch = Layers.ReviewChecksPatch.Parse(bundle.File(Layers.ReviewBundleLayout.ChecksPatchFile), bundle.Label, problems);
            // GitHub #176: a layer whose only change to the checks is an anchored patch of a check's text keeps its place too.
            var patchesChecks = prompts?.Patches.Any(p => p.Layer == bundle.Label
                && p.Target.StartsWith(Layers.ReviewPromptTargets.CheckPrefix, StringComparison.Ordinal)) == true;
            if (checks.Count > 0 || patch is not null || patchesChecks)
                layers.Add(new BundleCheckLayer(bundle.Label, checks, patch) { Lock = bundle.Lock, Index = index });
        }

        return layers;
    }

    /// <summary>
    /// GitHub #176: applies the layers' anchored patches of check texts (<c>check:&lt;id&gt;</c>) as the catalogue layers the checks: a
    /// layer's patches apply to the check as the layers up to it left it (a check a later layer replaces whole is patched from its new
    /// text); the patched text is parsed again, and the check records the patch in <see cref="ReviewCheck.PatchedBy"/>. A patch of a
    /// check no layer defines, or with a missing or locked anchor, is a conflict: the check keeps the text resolved before it.
    /// </summary>
    internal sealed class CheckPromptPatcher(Layers.ReviewPromptPatchSet set, string? repoLabel)
    {
        private readonly Dictionary<string, (Layers.ReviewPromptResolution Resolution, string? Text)> _targets = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _layers = new(StringComparer.Ordinal);

        public string? RepoLabel => repoLabel;

        public void ApplyLayer(string? label, Dictionary<string, ReviewCheck> byId)
        {
            if (label is null || !_layers.Add(label))
                return;
            foreach (var patch in set.Patches.Where(p => p.Layer == label && p.Target.StartsWith(Layers.ReviewPromptTargets.CheckPrefix, StringComparison.Ordinal)))
            {
                var id = patch.Target[Layers.ReviewPromptTargets.CheckPrefix.Length..];
                if (!_targets.TryGetValue(patch.Target, out var state))
                    state = (new Layers.ReviewPromptResolution(patch.Target, set), null);
                var resolution = state.Resolution;
                if (!byId.TryGetValue(id, out var check) || check.Text is null)
                {
                    if (resolution.Conflicted || patch.Problem is not null)
                        resolution.Apply(patch);
                    else
                        resolution.Refuse(patch, $"check '{id}' is not defined by this layer or one below it.");
                    _targets[patch.Target] = state;
                    continue;
                }

                if (!string.Equals(state.Text, check.Text, StringComparison.Ordinal))
                    resolution.Replace(check.Layer, Layers.ReviewPromptAnchors.Parse(check.Text, check.Layer, Layers.ReviewPromptAnchors.CheckHeading));
                var before = resolution.Records.Count;
                resolution.Apply(patch);
                var text = check.Text;
                if (resolution.Records.Skip(before).Any(r => r.Outcome == Layers.ReviewPromptPatchRecord.Applied))
                {
                    var patched = resolution.Documents[0].Doc.RenderMarked();
                    if (ReviewCheckParser.Parse(patched, check.Source, check.Category).Check is { } reparsed)
                    {
                        var what = patch.Extends ? "extends" : string.Join(", ", patch.Ops.Select(o => $"{o.Op} {o.Anchor}"));
                        // A new check, not `with`: omitted init properties would keep the pre-patch values, so Kind, Pattern
                        // and CompiledPattern are assigned from the reparse explicitly.
                        byId[check.Id] = new ReviewCheck(
                            reparsed.Id,
                            reparsed.Title,
                            reparsed.Category,
                            reparsed.Severity,
                            reparsed.Flags,
                            reparsed.Status,
                            reparsed.RequiresHuman,
                            reparsed.Triggers,
                            reparsed.RelatedFiles,
                            reparsed.Sections,
                            reparsed.PromptHash,
                            check.Source,
                            reparsed.OwnGroup)
                        {
                            DerivedFrom = check.DerivedFrom,
                            Model = reparsed.Model,
                            PatchedBy = [.. check.PatchedBy ?? [], $"prompt patched by {patch.Layer} ({what})"],
                            Text = patched,
                            Kind = reparsed.Kind,
                            Pattern = reparsed.Pattern,
                            CompiledPattern = reparsed.CompiledPattern,
                        };
                        text = patched;
                    }
                    else
                    {
                        resolution.Refuse(patch, $"the patched check '{id}' no longer parses; it keeps the text resolved before this patch.");
                    }
                }

                _targets[patch.Target] = (resolution, text);
            }
        }

        /// <summary>The layers whose check patches did not apply in their place (a layer the catalogue has no entry for), in layer order.</summary>
        public void ApplyRemaining(Dictionary<string, ReviewCheck> byId)
        {
            foreach (var label in set.Patches.Where(p => p.Target.StartsWith(Layers.ReviewPromptTargets.CheckPrefix, StringComparison.Ordinal))
                         .OrderBy(p => p.LayerIndex).Select(p => p.Layer).Distinct(StringComparer.Ordinal).ToList())
                ApplyLayer(label, byId);
        }

        public IReadOnlyList<Layers.ReviewPromptStampEntry> Entries() =>
            _targets.Values.Select(t => t.Resolution.Entry()).OrderBy(e => e.Target, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// GitHub #174: the catalogue with layer bundles: seeds, external sources and instance checks as before, then each bundle in
    /// layer order (its checks add or replace by id, then its patch disables or changes inherited checks), then the repo's checks
    /// and the repo bundle's patch. Patch ids no lower layer defines are added to <paramref name="problems"/>.
    /// GitHub #177: with <paramref name="items"/>, each patch's lock state against the checks below it is added before it applies. A
    /// patch whose checks drifted under the fields it sets (<c>drifted-touched</c>) keeps those fields at the override's values, which
    /// are what the last merge set; a patched check that is gone (<c>conflict</c>) is reported and the rest of the patch applies.
    /// </summary>
    internal static (IReadOnlyList<ReviewCheck> Checks, string Sources) Layer(IReadOnlyList<ReviewCheck> seeds, IReadOnlyList<ReviewCheck> external,
        IReadOnlyList<ReviewCheck> instance, IReadOnlyList<BundleCheckLayer> bundles, IReadOnlyList<ReviewCheck> repo, Layers.ReviewChecksPatch? repoPatch,
        List<string> problems, CheckPromptPatcher? checkPatches = null, List<Layers.ReviewLayerItemState>? items = null, Layers.ReviewLayerLock? repoLock = null,
        Layers.ReviewGuardSet? guards = null, List<Layers.ReviewGuardDecision>? decisions = null, string? repoName = null,
        IReadOnlyList<BundleCheckLayer>? pathLayers = null)
    {
        var byId = new Dictionary<string, ReviewCheck>(StringComparer.OrdinalIgnoreCase);
        foreach (var check in seeds.Concat(external).Concat(instance))
            byId[check.Id] = check;
        foreach (var layer in bundles)
        {
            foreach (var check in layer.Checks)
                Put(check, layer.Label, layer.Index);
            if (layer.Patch is { } patch)
                Track(layer.Label, patch, layer.Lock);
            layer.Patch?.Apply(byId, problems, guards, layer.Index, decisions);
            checkPatches?.ApplyLayer(layer.Label, byId);
        }

        // GitHub #179: the repo layer's checks and patch are bound by every guard of the instance and the bundles above it.
        var repoIndex = guards?.RepoIndex ?? int.MaxValue;
        var repoLabel = repoName ?? repoPatch?.Label ?? checkPatches?.RepoLabel ?? "repo";
        foreach (var check in repo)
            Put(check, repoLabel, repoIndex);
        if (repoPatch is not null)
            Track(repoPatch.Label, repoPatch, repoLock ?? Layers.ReviewLayerLock.Empty);
        repoPatch?.Apply(byId, problems, guards, repoIndex, decisions);
        if (checkPatches is not null)
            checkPatches.ApplyLayer(checkPatches.RepoLabel, byId);
        foreach (var layer in pathLayers ?? [])
        {
            foreach (var check in layer.Checks)
                Put(check, layer.Label, layer.Index);
            if (layer.Patch is { } pathPatch)
                Track(layer.Label, pathPatch, layer.Lock);
            layer.Patch?.Apply(byId, problems, guards, layer.Index, decisions);
            checkPatches?.ApplyLayer(layer.Label, byId);
        }

        if (checkPatches is not null)
        {
            checkPatches.ApplyRemaining(byId);
            problems.AddRange(checkPatches.Entries().SelectMany(e => e.Conflicts()));
        }

        var (checks, sources) = Layer([], [], byId.Values.ToList(), []);
        // Layer() above counts seed, instance, repo and source checks; bundle checks are counted per bundle here.
        var parts = sources == "no checks" ? new List<string>() : [sources];
        parts.AddRange(checks.Where(c => c.Source.StartsWith(ReviewCheck.BundlePrefix, StringComparison.Ordinal))
            .GroupBy(c => c.Layer).Select(g => $"{g.Count()} from {g.Key}"));
        sources = parts.Count == 0 ? "no checks" : string.Join(", ", parts);

        var disabled = checks.Count(c => c.Status == Layers.ReviewChecksPatch.DisabledStatus);
        var patched = checks.Count(c => c.PatchedBy is { Count: > 0 });
        if (patched > 0)
            sources += $"; {patched} patched by layers ({disabled} disabled)";
        if (decisions is { Count: > 0 })
            sources += $"; {decisions.Count} change(s) refused by guards";
        return (checks, sources);

        // GitHub #179: a check that replaces a locked one by id is refused; the run keeps the definition above it.
        void Put(ReviewCheck check, string label, int index)
        {
            if (byId.TryGetValue(check.Id, out var existing) && Layers.ReviewGuardEnforcement.Replace(guards, label, index, existing, check) is { } refused)
            {
                decisions?.Add(refused);
                return;
            }

            byId[check.Id] = check;
        }

        void Track(string label, Layers.ReviewChecksPatch patch, Layers.ReviewLayerLock lockFile)
        {
            if (items is null)
                return;
            var item = Layers.ReviewLayerDrift.Checks(label, patch, byId, lockFile);
            items.Add(item with
            {
                Action = item.State switch
                {
                    Layers.ReviewDriftStates.Conflict => "applied without the checks that are gone upstream (the run uses the rest of the catalogue as it is)",
                    Layers.ReviewDriftStates.DriftedTouched => $"{Layers.ReviewDriftStates.KeptLastMerged}: the patched fields keep the override's values",
                    _ => Layers.ReviewLayerDrift.ActionOf(item.State),
                },
            });
        }
    }

    private List<ReviewCheck> LoadInstance(List<string> problems, string? instanceChecksPath = null)
    {
        var root = string.IsNullOrWhiteSpace(instanceChecksPath) ? settings.Value.InstanceChecksPath : instanceChecksPath;
        if (string.IsNullOrWhiteSpace(root))
            return [];
        if (!Directory.Exists(root))
        {
            problems.Add($"Review:InstanceChecksPath '{root}' does not exist.");
            return [];
        }

        var checks = new List<ReviewCheck>();
        foreach (var file in InstanceFiles(root))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (Add(ReviewCheckParser.Parse(File.ReadAllText(file), $"instance:{relative}", CategoryOf(relative)), problems) is { } check)
                checks.Add(check);
        }

        return checks;
    }

    /// <summary>
    /// The instance folder's <c>*.md</c> files, recursively, skipping every entry whose name starts with
    /// <c>..</c> (GitHub #82): a Kubernetes ConfigMap or Secret volume holds each file as a link into
    /// <c>..data</c>, which links to a timestamped <c>..2026_...</c> folder, so a plain recursive walk
    /// reads every check two or three times. The links at the top are read; the hidden folders are not.
    /// </summary>
    internal static IReadOnlyList<string> InstanceFiles(string root)
    {
        var files = new List<string>();
        var pending = new Stack<string>([root]);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            files.AddRange(Directory.EnumerateFiles(directory, "*.md").Where(f => !Hidden(f)));
            foreach (var child in Directory.EnumerateDirectories(directory).Where(d => !Hidden(d)))
                pending.Push(child);
        }

        return files.Order(StringComparer.Ordinal).ToList();

        static bool Hidden(string path) => Path.GetFileName(path).StartsWith("..", StringComparison.Ordinal);
    }

    /// <summary>The embedded seed set (<c>Application/Review/Checks/Seed/&lt;category&gt;/&lt;id&gt;.md</c>).</summary>
    public List<ReviewCheck> LoadSeeds(List<string> problems)
    {
        var assembly = typeof(ReviewCheckCatalogue).Assembly;
        var checks = new List<ReviewCheck>();
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith(SeedResourcePrefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            using var stream = assembly.GetManifestResourceStream(name)!;
            using var reader = new StreamReader(stream);
            var relative = name[SeedResourcePrefix.Length..].Replace('\\', '/');
            if (Add(ReviewCheckParser.Parse(reader.ReadToEnd(), $"seed:{relative}", CategoryOf(relative)), problems) is { } check)
                checks.Add(check);
        }

        return checks.OrderBy(c => c.Id, StringComparer.Ordinal).ToList();
    }

    private ReviewCheck? Add(ReviewCheckParseResult result, List<string> problems)
    {
        problems.AddRange(result.Errors);
        foreach (var warning in result.Warnings)
            logger.LogDebug("Review check: {Warning}", warning);
        return result.Check;
    }

    /// <summary>The first folder of <c>&lt;category&gt;/&lt;id&gt;.md</c>, or <c>general</c> for a file at the root.</summary>
    private static string CategoryOf(string relative) => relative.Contains('/') ? relative[..relative.IndexOf('/')] : "general";
}
