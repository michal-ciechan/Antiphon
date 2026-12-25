using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.FileSystemGlobbing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review.Layers;

/// <summary>
/// GitHub #174 point 8: an eval variant's candidate for one layer: the same layer read from another ref, commit, repo or folder,
/// so a suite runs with the candidate layer against the current one. <see cref="Layer"/> is <c>org</c>, <c>team</c> or
/// <c>facet</c>; <see cref="Name"/> limits a team candidate to that team and names the facet a facet candidate selects.
/// </summary>
public sealed record ReviewBundleOverride
{
    public string? Layer { get; init; }
    public string? Name { get; init; }
    public string? Repo { get; init; }
    public string? Path { get; init; }
    public string? Ref { get; init; }
    public string? Sha { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsEmpty => string.IsNullOrWhiteSpace(Layer);

    [System.Text.Json.Serialization.JsonIgnore]
    public string Kind => (Layer ?? "").Trim().ToLowerInvariant();

    /// <summary>Why the candidate cannot apply, or null.</summary>
    public string? Problem()
    {
        if (!ReviewLayerKinds.Overridable.Contains(Kind))
            return $"bundle layer '{Layer}' is not one of {string.Join(", ", ReviewLayerKinds.Overridable)}.";
        if (new[] { Repo, Path, Ref, Sha }.All(string.IsNullOrWhiteSpace))
            return $"the {Kind} bundle candidate names no repo, path, ref or sha.";
        if (Kind == ReviewLayerKinds.Facet && string.IsNullOrWhiteSpace(Name))
            return "a facet bundle candidate needs the facet's name.";
        return new[] { Layer, Name, Repo, Path, Ref, Sha }.Any(v => v is { Length: > 200 }) ? "bundle candidate fields are at most 200 characters." : null;
    }

    /// <summary><paramref name="source"/> with this candidate's fields over it (a new source when the layer has none).</summary>
    public ReviewBundleSourceSettings? Over(ReviewBundleSourceSettings? source)
    {
        if (source is null && string.IsNullOrWhiteSpace(Repo))
            return null;
        var result = source?.Clone() ?? new ReviewBundleSourceSettings();
        if (!string.IsNullOrWhiteSpace(Repo))
            result.Repo = Repo.Trim();
        if (Path is not null)
            result.Path = Path.Trim();
        if (!string.IsNullOrWhiteSpace(Sha))
        {
            result.Sha = Sha.Trim();
            result.Ref = Ref?.Trim();
        }
        else if (!string.IsNullOrWhiteSpace(Ref))
        {
            result.Ref = Ref.Trim();
            result.Sha = null;
        }

        return result;
    }
}

/// <summary>
/// GitHub #192: one candidate file for a run's layer: written into that layer's bundle (added, or in place of the file at
/// <see cref="Path"/>) as if a change were merged, so an eval variant runs a learn proposal's patch before its pull request merges.
/// A repo-layer file adds a repo bundle when the repo has none.
/// </summary>
public sealed record ReviewLayerFileOverride
{
    /// <summary><c>repo</c>, <c>team</c> or <c>org</c>.</summary>
    public string? Layer { get; init; }

    /// <summary>The file inside the bundle (<c>prompts/learn-1a2b3c4d.patch.md</c>, <c>checks.patch.yaml</c>, <c>checks/learn/x.md</c>).</summary>
    public string? Path { get; init; }

    public string? Text { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string Kind => (Layer ?? "").Trim().ToLowerInvariant();

    /// <summary>Why the file cannot apply, or null.</summary>
    public string? Problem()
    {
        if (Kind is not (ReviewLayerKinds.Repo or ReviewLayerKinds.Team or ReviewLayerKinds.Org))
            return $"file layer '{Layer}' is not one of repo, team, org.";
        if (string.IsNullOrWhiteSpace(Path) || Path.Contains("..", StringComparison.Ordinal) || Path.StartsWith('/') || !ReviewBundleLayout.InLayout(Path.Trim()))
            return $"file '{Path}' is not a bundle file (checks/*.md, prompts/*.md, checks.patch.yaml, ...).";
        return Text is null || Text.Length > ReviewBundleReader.MaxFileChars ? $"file '{Path}' needs text of at most {ReviewBundleReader.MaxFileChars} characters." : null;
    }

    /// <summary>
    /// <paramref name="bundles"/> with each usable file written into the last bundle of its layer (marked a candidate); a repo-layer file with
    /// no repo bundle goes into <paramref name="newRepo"/>'s bundle when given. The list itself when no file applies.
    /// </summary>
    public static IReadOnlyList<ReviewBundle> Apply(IReadOnlyList<ReviewBundle> bundles, IReadOnlyList<ReviewLayerFileOverride>? files,
        Func<ReviewBundle>? newRepo = null)
    {
        var usable = (files ?? []).Where(f => f.Problem() is null).ToList();
        if (usable.Count == 0)
            return bundles;
        var list = bundles.ToList();
        foreach (var file in usable)
        {
            var index = list.FindLastIndex(b => b.Kind == file.Kind);
            if (index < 0 && file.Kind == ReviewLayerKinds.Repo && newRepo is not null)
            {
                list.Add(newRepo());
                index = list.Count - 1;
            }

            if (index < 0)
                continue;
            // A new record, not `with`: the bundle caches its hash.
            var b = list[index];
            var written = new SortedDictionary<string, string>(b.Files.ToDictionary(), StringComparer.Ordinal) { [file.Path!.Trim()] = file.Text! };
            list[index] = new ReviewBundle(b.Kind, b.Name, b.Host, b.Repo, b.Root, b.Sha, b.Pinned, b.Ref, written, b.FacetNames)
            {
                Candidate = true, Selected = b.Selected, FacetLayers = b.FacetLayers, ScopeRepo = b.ScopeRepo, ScopeTeam = b.ScopeTeam,
                LockContext = b.LockContext,
            };
        }

        return list;
    }
}

/// <summary>GitHub #174: the bundles a run reads, in layer order (org, team, facets, repo), and the stamp recorded on it.</summary>
public sealed record ReviewResolvedLayers(IReadOnlyList<ReviewBundle> Bundles, ReviewConfigBundleStamp? Stamp)
{
    public static readonly ReviewResolvedLayers None = new([], null);

    /// <summary>Each layer's workflow overlay, in layer order: the stack applied over the effective default graph.</summary>
    public IReadOnlyList<(string Layer, string Yaml)> WorkflowOverlays => Bundles
        .Select(b => (b.Label, Yaml: b.File(ReviewBundleLayout.WorkflowFile)))
        .Where(o => o.Yaml is not null).Select(o => (o.Label, o.Yaml!)).ToList();

    /// <summary>GitHub #177: each bundle's <c>sources.lock</c> by label, what its workflow overlay was written against.</summary>
    public IReadOnlyDictionary<string, ReviewLayerLock> Locks => Bundles.GroupBy(b => b.Label, StringComparer.Ordinal)
        .ToDictionary(g => g.Key, g => g.First().Lock, StringComparer.Ordinal);
}

/// <summary>
/// GitHub #174: resolves the layer stack of one run: system defaults and the org/instance layer (today's instance settings and
/// files, then <c>Review:Layers:Org</c>), the run's team from <c>Review:Layers:Teams</c>, the facets <see cref="IReviewFacetSelector"/>
/// picks, the repo's <c>.antiphon/review/</c> at the base SHA, then one path bundle selected from that repo's <c>layer.yaml</c>
/// <c>paths:</c> (CARD-2337), then the run's and eval variant's candidates. Bundles are read through
/// the code host's file reads at a pinned commit, or at the commit a floating ref resolves to now (GitHub #67's source machinery),
/// and the run is stamped with exactly what was read, so its later steps read the same commits.
/// GitHub #175: the team is the one the run (or its eval variant) chooses, else the explicit map <c>Review:Layers:RepoTeams</c>
/// (per path for a monorepo), else the repo's layer team (the team policy layers and trigger rules use: GitHub #100, #160). The
/// facets are every folder of the facets source (<c>Review:Layers:Facets</c>) and every org or team bundle's <c>facets/&lt;name&gt;/</c>,
/// each with the selectors its <c>layer.yaml</c> declares; the selector picks those the PR's production files match, plus the ones
/// the run forces and minus the ones it excludes, in the declared <c>facetOrder</c>. A chosen facet applies from every bundle that
/// holds it, lowest first (the facets source, then the org's, then the team's). The stamp says why for the team and every facet.
/// </summary>
public sealed class ReviewLayerResolver(
    IOptions<ReviewSettings> settings,
    CodeHostRouter router,
    ReviewTriggerSnapshot? triggers = null,
    IReviewFacetSelector? facetSelector = null,
    ILogger<ReviewLayerResolver>? logger = null)
{
    /// <summary>
    /// What a resolution reads: the run's repo, base, changed paths, an explicit team (else the run's choice, the repo-to-team map
    /// or the repo's layer team) and eval candidates; GitHub #175: the run's and the eval variant's layer selection.
    /// </summary>
    public sealed record Context(ReviewHost Host, string Repo, string? RepositoryKey, int? PrNumber, string? BaseRef, string? HeadRef, string? BaseSha,
        IReadOnlyList<string> ChangedPaths, string? Team = null, IReadOnlyList<ReviewBundleOverride>? Overrides = null,
        ReviewLayerSelection? Selection = null, ReviewLayerSelection? VariantSelection = null, IReadOnlyList<ReviewLayerFileOverride>? Files = null);

    /// <summary>At most this many facets are read from the facets source's folder.</summary>
    public const int MaxFacets = 50;

    public async Task<ReviewResolvedLayers> ResolveAsync(Context context, CancellationToken ct)
    {
        var layers = settings.Value.Layers ?? new ReviewLayerSettings();
        var overrides = (context.Overrides ?? []).Where(o => !o.IsEmpty && o.Problem() is null).ToList();
        if (!layers.IsConfigured && overrides.Count == 0 && context.Files is not { Count: > 0 })
            return ReviewResolvedLayers.None;

        var problems = new List<string>();
        var bundles = new List<ReviewBundle>();
        var (chosenTeam, chosenBy, force, exclude) = ReviewLayerSelection.Merge(context.Selection, context.VariantSelection);

        // Org: above the instance's own settings and files.
        var orgCandidate = overrides.FirstOrDefault(o => o.Kind == ReviewLayerKinds.Org);
        if ((orgCandidate is null ? layers.Org : orgCandidate.Over(layers.Org)) is { } org)
            await AddAsync(ReviewLayerKinds.Org, ReviewLayerKinds.Org, org, ReviewBundleLayout.Root(org.Path), orgCandidate is not null, "the org layer");

        // Team: an explicit or chosen team, else the repo-to-team map (per path for a monorepo), else the repo's layer team.
        string? team = null;
        string? teamReason = null;
        var teamCandidate = overrides.FirstOrDefault(o => o.Kind == ReviewLayerKinds.Team);
        if (layers.Teams.Count > 0 || teamCandidate is not null)
        {
            (team, teamReason) = context.Team is { } given ? (ReviewTriggerSnapshot.NormalizeTeam(given), "given")
                : chosenTeam is { } chosen ? (ReviewTriggerSnapshot.NormalizeTeam(chosen), chosenBy)
                : ReviewLayerTeams.Mapped(layers, context.Repo, context.ChangedPaths) is { } mapped ? (mapped.Team, mapped.Reason)
                : await LayerTeamAsync(context, problems, ct);
            if (team is null)
            {
                teamReason = null;
                problems.Add("The repo has no layer team; no team bundle applies.");
            }
            else
            {
                if (teamCandidate?.Name is { Length: > 0 } wanted && !SameTeam(wanted, team))
                    teamCandidate = null;
                var source = TeamSource(layers, team);
                if ((teamCandidate is null ? source : teamCandidate.Over(source)) is { } teamSource)
                    await AddAsync(ReviewLayerKinds.Team, team, teamSource, Template(teamSource.Path, team: team), teamCandidate is not null,
                        context.Team is null ? $"team {team} ({teamReason})" : $"team {team}");
                else
                    problems.Add($"Team {team} has no bundle (no Review:Layers:Teams entry for it and no '{ReviewLayerSettings.DefaultTeam}').");
            }
        }

        // Facets (GitHub #175): every facet the facets source holds and every org/team bundle's facets/<name>/, with their selectors.
        var holders = new SortedDictionary<string, List<FacetHolder>>(StringComparer.Ordinal);
        if (layers.Facets is { } facetsSource)
        {
            foreach (var holder in await SharedFacetsAsync(facetsSource))
                Hold(holder);
        }

        foreach (var parent in bundles.Where(b => b.Kind is ReviewLayerKinds.Org or ReviewLayerKinds.Team))
        {
            foreach (var name in parent.FacetNames)
                Hold(new FacetHolder(name, parent.Host, parent.Repo, (parent.Root.Length == 0 ? "" : parent.Root + "/") + ReviewBundleLayout.FacetsFolder + name,
                    parent.Sha, parent.Pinned, parent.Ref, parent.Label, parent.FacetLayers.GetValueOrDefault(name), Shared: false));
        }

        // An eval variant's facet candidate is applied whatever the diff holds.
        foreach (var candidate in overrides.Where(o => o.Kind == ReviewLayerKinds.Facet))
        {
            exclude.Remove(candidate.Name!.Trim());
            force[candidate.Name!.Trim()] = "an eval candidate";
        }

        var selectors = new Dictionary<string, ReviewFacetSelectors>(StringComparer.Ordinal);
        foreach (var (name, list) in holders)
        {
            foreach (var holder in list)
            {
                if (ReviewBundleLayerFile.Parse(holder.LayerYaml, $"facet {name} of {holder.Of}", problems).Selectors is { IsEmpty: false } declared)
                    selectors[name] = declared;
            }
        }

        var order = bundles.Select(b => b.Layer().FacetOrder).LastOrDefault(o => o.Count > 0) ?? layers.FacetOrder;
        var decisions = (facetSelector ?? new ReviewFacetSelector()).Select(new ReviewFacetSelectionContext(context.Repo, context.ChangedPaths, holders.Keys.ToList())
        {
            Selectors = selectors, Order = order, Force = force, Exclude = exclude,
        }).ToList();
        foreach (var (name, by) in force.Where(f => !decisions.Any(d => d.Name == f.Key)))
            decisions.Add(new ReviewFacetChoice(name, $"forced by {by}"));
        foreach (var choice in decisions.Where(d => d.Selected))
        {
            var before = bundles.Count;
            var candidate = overrides.FirstOrDefault(o => o.Kind == ReviewLayerKinds.Facet && o.Name!.Trim() == choice.Name);
            var held = holders.GetValueOrDefault(choice.Name) ?? [];
            if (candidate?.Over(layers.Facets) is { } candidateSource)
                await AddAsync(ReviewLayerKinds.Facet, choice.Name, candidateSource, Template(candidateSource.Path, facet: choice.Name), true,
                    $"facet {choice.Name}: {choice.Reason}");
            else if (held.FirstOrDefault(h => h.Shared) is { } shared)
                await ReadAsync(ReviewLayerKinds.Facet, choice.Name, shared.Host, shared.Repo, shared.Root, shared.Sha, shared.Pinned, shared.Ref, false,
                    $"facet {choice.Name}: {choice.Reason}");
            foreach (var nested in held.Where(h => !h.Shared))
                await ReadAsync(ReviewLayerKinds.Facet, choice.Name, nested.Host, nested.Repo, nested.Root, nested.Sha, nested.Pinned, nested.Ref, false,
                    $"facet {choice.Name} of {nested.Of}: {choice.Reason}");
            if (bundles.Count == before)
                problems.Add($"Facet {choice.Name} was chosen but no bundle holds it.");
        }

        // Repo: its own bundle files at the base SHA (D-8: never the head's).
        if (layers.IsConfigured && context.BaseSha is { Length: > 0 } baseSha)
        {
            try
            {
                var binding = router.Resolve(context.Host, context.Repo, context.PrNumber, context.BaseRef, context.HeadRef);
                if (binding.Host.Capabilities.CanReadFiles)
                {
                    binding = binding with { Target = binding.Target with { Repository = CodeHostRepositoryIdentity.Parse(context.RepositoryKey) } };
                    // GitHub #176: with its anchored prompt patches (prompts/*.patch.md).
                    var files = await ReviewBundleReader.ReadRepoAsync(binding.Host, binding.Target, baseSha, ct);
                    if (files.Count > 0)
                        bundles.Add(new ReviewBundle(ReviewLayerKinds.Repo, context.Repo, context.Host, context.Repo, ReviewBundleLayout.RepoRoot, baseSha,
                            true, null, files, [])
                        {
                            Selected = "the repo's .antiphon/review at the base SHA",
                            LockContext = ReviewLayerLock.ContextOf(bundles.Select(b => b.Entry())),
                        });
                    if (files.TryGetValue(ReviewBundleLayout.LayerFile, out var layerText)
                        && ChoosePath(ReviewBundleLayerFile.Parse(layerText, $"repo {ReviewBundleLayout.RepoRoot}@{ReviewBundle.Short(baseSha)}", problems).Paths,
                            context.ChangedPaths) is { } winner)
                    {
                        var folder = ReviewBundleLayout.RepoRoot + "/" + ReviewBundleLayout.PathsFolder + winner.Name;
                        var selected = $"path {winner.Name} (owns {winner.Owned} of {winner.Total} changed files ({winner.Glob}))";
                        try
                        {
                            var (pathFiles, _) = await ReviewBundleReader.ReadAsync(binding.Host, binding.Target, baseSha, folder,
                                $"path {winner.Name}", problems, ct);
                            bundles.Add(new ReviewBundle(ReviewLayerKinds.Path, winner.Name, context.Host, context.Repo, folder, baseSha,
                                true, null, pathFiles, []) { Selected = selected });
                        }
                        catch (CodeHostException ex)
                        {
                            problems.Add($"path {winner.Name}: {folder}@{ReviewBundle.Short(baseSha)} could not be read ({ex.Message}); the path bundle was left out.");
                        }
                    }
                }
            }
            catch (CodeHostException ex)
            {
                problems.Add($"repo {ReviewBundleLayout.RepoRoot}@{ReviewBundle.Short(baseSha)} could not be read ({ex.Message}); the repo bundle was left out.");
            }
        }

        // GitHub #192: an eval variant's candidate files (a learn proposal's patch), written into their layers as if merged.
        if (context.Files is { Count: > 0 } candidateFiles)
        {
            var written = ReviewLayerFileOverride.Apply(bundles, candidateFiles, context.BaseSha is { Length: > 0 } repoBase
                ? () => new ReviewBundle(ReviewLayerKinds.Repo, context.Repo, context.Host, context.Repo, ReviewBundleLayout.RepoRoot, repoBase, true, null,
                    new Dictionary<string, string>(StringComparer.Ordinal), [])
                {
                    Selected = "the repo's .antiphon/review at the base SHA",
                    LockContext = ReviewLayerLock.ContextOf(bundles.Select(b => b.Entry())),
                }
                : null);
            foreach (var file in candidateFiles.Where(f => f.Problem() is { } || !written.Any(b => b.Kind == f.Kind)))
                problems.Add($"candidate file {file.Layer}:{file.Path} was not applied ({file.Problem() ?? $"the run reads no {file.Kind} layer"}).");
            bundles.Clear();
            bundles.AddRange(written);
        }

        if (problems.Count > 0)
            logger?.LogInformation("Review layers for {Repo}: {Problems}", context.Repo, string.Join("; ", problems));
        // GitHub #204: read for this repo and team, so a scoped file of a shared bundle (a learn proposal's) applies only to its scope.
        return new ReviewResolvedLayers(bundles.Select(b => b.For(context.Repo, team)).ToList(),
            ReviewConfigBundleStamp.Of(bundles, team, decisions, problems, teamReason));

        void Hold(FacetHolder holder)
        {
            if (!holders.TryGetValue(holder.Name, out var list))
                holders[holder.Name] = list = [];
            list.Add(holder);
        }

        // The facets source: resolved once, its folder above {facet} listed, and each facet's layer.yaml read.
        async Task<IReadOnlyList<FacetHolder>> SharedFacetsAsync(ReviewBundleSourceSettings source)
        {
            var template = ReviewBundleLayout.Root(source.Path);
            var at = template.IndexOf("{facet}", StringComparison.Ordinal);
            if (at < 0 || (at > 0 && template[at - 1] != '/') || (at + 7 < template.Length && template[at + 7] != '/'))
            {
                problems.Add($"{ReviewLayerSettings.SectionName}:Facets:Path '{source.Path}' needs '{{facet}}' as a whole folder name; no shared facet was read.");
                return [];
            }

            var resolved = await ReviewSources.ResolveAsync(router, new ReviewSourceSettings
            {
                Name = "layer:facet/*", Host = source.Host, Repo = source.Repo, Path = template, Sha = source.Sha, Ref = source.Ref,
                Mode = ReviewLayerWatch.LayerMode,
            }, problems, ct);
            if (resolved is null)
                return [];
            var folder = template[..at].TrimEnd('/');
            var prefix = folder.Length == 0 ? "" : folder + "/";
            try
            {
                var names = (await resolved.Binding.Host.ListFilesAsync(resolved.Binding.Target, resolved.Sha, folder, ct))
                    .Where(p => p.StartsWith(prefix, StringComparison.Ordinal))
                    .Select(p => p[prefix.Length..])
                    .Where(rest => rest.IndexOf('/') > 0)
                    .Select(rest => rest[..rest.IndexOf('/')])
                    .Where(ReviewLayerSettings.IsFacetName)
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
                if (names.Count > MaxFacets)
                {
                    problems.Add($"the facets source holds {names.Count} facets; the first {MaxFacets} by name were read.");
                    names = names.Take(MaxFacets).ToList();
                }

                var found = new List<FacetHolder>();
                foreach (var name in names)
                {
                    var root = Template(source.Path, facet: name);
                    var layerFile = await ReviewBundleReader.ReadNamedAsync(resolved.Binding.Host, resolved.Binding.Target, resolved.Sha, root,
                        [ReviewBundleLayout.LayerFile], ct);
                    found.Add(new FacetHolder(name, source.Host, source.Repo.Trim(), root, resolved.Sha, resolved.Pinned, source.Ref,
                        $"the facets source {source.Repo.Trim()}:{template}", layerFile.GetValueOrDefault(ReviewBundleLayout.LayerFile), Shared: true));
                }

                return found;
            }
            catch (CodeHostException ex)
            {
                problems.Add($"the facets source {source.Repo}:{folder}@{ReviewBundle.Short(resolved.Sha)} could not be listed ({ex.Message}); no shared facet applies.");
                return [];
            }
        }

        async Task AddAsync(string kind, string name, ReviewBundleSourceSettings source, string root, bool candidate, string why)
        {
            var label = $"{kind} {name}";
            var resolved = await ReviewSources.ResolveAsync(router, new ReviewSourceSettings
            {
                Name = $"layer:{kind}/{name}", Host = source.Host, Repo = source.Repo, Path = root, Sha = source.Sha, Ref = source.Ref,
                Mode = ReviewLayerWatch.LayerMode,
            }, problems, ct);
            if (resolved is null)
                return;
            await ReadAsync(kind, name, source.Host, source.Repo.Trim(), root, resolved.Sha, resolved.Pinned, source.Ref, candidate,
                candidate ? $"{why} (eval candidate)" : why, label);
        }

        async Task ReadAsync(string kind, string name, ReviewHost host, string repo, string root, string sha, bool pinned, string? reference,
            bool candidate, string why, string? label = null)
        {
            try
            {
                var binding = router.Resolve(host, repo, null, null, null);
                var (files, facets) = await ReviewBundleReader.ReadAsync(binding.Host, binding.Target, sha, root, label ?? $"{kind} {name}", problems, ct);
                if (files.Count == 0 && facets.Count == 0)
                    problems.Add($"{kind} {name}: {repo}:{(root.Length == 0 ? "." : root)}@{ReviewBundle.Short(sha)} holds no bundle files.");
                // GitHub #175: an org or team bundle's nested facets' layer.yaml, for their selectors (a facet's own facets are not read).
                var facetLayers = kind == ReviewLayerKinds.Facet || facets.Count == 0 ? new Dictionary<string, string>()
                    : (await ReviewBundleReader.ReadNamedAsync(binding.Host, binding.Target, sha, root,
                        facets.Select(f => ReviewBundleLayout.FacetsFolder + f + "/" + ReviewBundleLayout.LayerFile), ct))
                    .ToDictionary(f => f.Key[ReviewBundleLayout.FacetsFolder.Length..^(ReviewBundleLayout.LayerFile.Length + 1)], f => f.Value, StringComparer.Ordinal);
                bundles.Add(new ReviewBundle(kind, name, host, repo, root, sha, pinned, reference, files, facets)
                    { Candidate = candidate, Selected = why, FacetLayers = facetLayers });
            }
            catch (CodeHostException ex)
            {
                problems.Add($"{kind} {name}: {repo}:{root}@{ReviewBundle.Short(sha)} could not be read ({ex.Message}); the layer was left out.");
            }
        }
    }

    /// <summary>
    /// GitHub #179: the org bundle as a run would read it now (<c>Review:Layers:Org</c>), for checking an API write against the org's
    /// guards before any run; null when no org bundle is configured or it cannot be read (<paramref name="problems"/> says why).
    /// </summary>
    public Task<ReviewBundle?> OrgBundleAsync(List<string> problems, CancellationToken ct) =>
        settings.Value.Layers?.Org is { } org
            ? BundleAsync(ReviewLayerKinds.Org, ReviewLayerKinds.Org, org, ReviewBundleLayout.Root(org.Path), "the org layer", problems, ct)
            : Task.FromResult<ReviewBundle?>(null);

    /// <summary>
    /// GitHub #302: the bundle of <paramref name="team"/> (<c>org/team</c>) as a run of that team would read it now: its
    /// <c>Review:Layers:Teams</c> entry, its slug's or the default template's; null when it has none or it cannot be read
    /// (<paramref name="problems"/> says why).
    /// </summary>
    public Task<ReviewBundle?> TeamBundleAsync(string team, List<string> problems, CancellationToken ct) =>
        settings.Value.Layers is { } layers && ReviewTriggerSnapshot.NormalizeTeam(team) is { } key && TeamSource(layers, key) is { } source
            ? BundleAsync(ReviewLayerKinds.Team, key, source, Template(source.Path, team: key), $"team {key}", problems, ct)
            : Task.FromResult<ReviewBundle?>(null);

    private async Task<ReviewBundle?> BundleAsync(string kind, string name, ReviewBundleSourceSettings source, string root, string selected,
        List<string> problems, CancellationToken ct)
    {
        var resolved = await ReviewSources.ResolveAsync(router, new ReviewSourceSettings
        {
            Name = $"layer:{kind}/{name}", Host = source.Host, Repo = source.Repo, Path = root, Sha = source.Sha, Ref = source.Ref,
            Mode = ReviewLayerWatch.LayerMode,
        }, problems, ct);
        if (resolved is null)
            return null;
        try
        {
            var binding = router.Resolve(source.Host, source.Repo.Trim(), null, null, null);
            var (files, facets) = await ReviewBundleReader.ReadAsync(binding.Host, binding.Target, resolved.Sha, root, $"{kind} {name}", problems, ct);
            return new ReviewBundle(kind, name, source.Host, source.Repo.Trim(), root, resolved.Sha, resolved.Pinned, source.Ref, files, facets)
                { Selected = selected };
        }
        catch (CodeHostException ex)
        {
            var label = kind == ReviewLayerKinds.Org ? kind : $"{kind} {name}";
            problems.Add($"{label}: {source.Repo}:{root}@{ReviewBundle.Short(resolved.Sha)} could not be read ({ex.Message}).");
            return null;
        }
    }

    /// <summary>
    /// The run's bundles again, at the commits its stamp recorded: the org, team and facet bundles as stamped, and the repo and path
    /// bundles at <paramref name="baseSha"/> (the iteration's base, as the repo's checks are read). A bundle that cannot be read is reported.
    /// </summary>
    public async Task<IReadOnlyList<ReviewBundle>> LoadAsync(ReviewConfigBundleStamp stamp, CodeHostBinding run, string baseSha, List<string> problems,
        CancellationToken ct, IReadOnlyList<ReviewLayerFileOverride>? files = null)
    {
        var bundles = new List<ReviewBundle>();
        // GitHub #192: the run's candidate files (an eval variant's learn proposal patch) are written again into their layers.
        IReadOnlyList<ReviewLayerFileOverride> Candidates(string kind) => (files ?? []).Where(f => f.Kind == kind).ToList();
        foreach (var entry in stamp.Bundles)
        {
            try
            {
                if (entry.Kind == ReviewLayerKinds.Repo)
                {
                    if (!run.Host.Capabilities.CanReadFiles || baseSha.Length == 0)
                        continue;
                    var repoFiles = await ReviewBundleReader.ReadRepoAsync(run.Host, run.Target, baseSha, ct);
                    bundles.AddRange(ReviewLayerFileOverride.Apply([new ReviewBundle(entry.Kind, entry.Name, entry.Host, entry.Repo, entry.Path, baseSha, true,
                        null, repoFiles, []) { Selected = entry.Selected, LockContext = ReviewLayerLock.ContextOf(stamp.Bundles) }], Candidates(entry.Kind)));
                    continue;
                }

                if (entry.Kind == ReviewLayerKinds.Path)
                {
                    if (baseSha.Length == 0)
                        continue;
                    var pathBinding = router.Resolve(entry.Host, entry.Repo, null, null, null);
                    var (pathFiles, pathFacets) = await ReviewBundleReader.ReadAsync(pathBinding.Host, pathBinding.Target, baseSha, entry.Path,
                        $"{entry.Kind} {entry.Name}", problems, ct);
                    var pathBundle = new ReviewBundle(entry.Kind, entry.Name, entry.Host, entry.Repo, entry.Path, baseSha, entry.Pinned,
                        entry.Ref, pathFiles, pathFacets) { Candidate = entry.Candidate == true, Selected = entry.Selected };
                    if (pathBundle.Hash != entry.Hash)
                        problems.Add($"{pathBundle.Label} reads differently from intake (hash {ReviewBundle.Short(entry.Hash)}, now {ReviewBundle.Short(pathBundle.Hash)}).");
                    bundles.Add(pathBundle);
                    continue;
                }

                var bundle = ReviewLayerFileOverride.Apply([await ReadStampedAsync(entry, problems, ct)], Candidates(entry.Kind))[0];
                if (bundle.Hash != entry.Hash)
                    problems.Add($"{bundle.Label} reads differently from intake (hash {ReviewBundle.Short(entry.Hash)}, now {ReviewBundle.Short(bundle.Hash)}).");
                bundles.Add(bundle);
            }
            catch (CodeHostException ex)
            {
                problems.Add($"{entry.Kind} {entry.Name}@{ReviewBundle.Short(entry.Sha)} could not be read ({ex.Message}); the layer was left out.");
            }
        }

        // GitHub #204: read for the run's repo and team (a scoped file of a shared bundle applies only to its scope).
        return bundles.Select(b => b.For(run.Target.Repo, stamp.Team)).ToList();
    }

    /// <summary>
    /// CARD-2338 S4: the org, team and facet bundles of a run's stamp, in stamp order, exactly as stamped: each read at its recorded full commit
    /// and checked against its recorded hash and file count, with no candidate file written in. Null, with every reason in
    /// <paramref name="problems"/>, when any is a candidate, names no full commit, cannot be read or reads differently: a partial or
    /// mismatched result is never returned. The repo and path layers are not read.
    /// </summary>
    public async Task<IReadOnlyList<ReviewBundle>?> LoadStampedUpstreamAsync(ReviewConfigBundleStamp stamp, string? repo, List<string> problems,
        CancellationToken ct)
    {
        var bundles = new List<ReviewBundle>();
        var refused = false;
        foreach (var entry in stamp.Bundles.Where(e => ReviewLayerKinds.AboveRepo(e.Kind)))
        {
            var label = ReviewConfigBundleStamp.Label(entry);
            if (entry.Candidate == true)
            {
                problems.Add($"{label} is an eval candidate; a candidate layer never supplies a repo lock's parent.");
                refused = true;
                continue;
            }

            if (!IsFullCommit(entry.Sha))
            {
                problems.Add($"{label} records no full commit ('{entry.Sha}'); its pin is unavailable.");
                refused = true;
                continue;
            }

            try
            {
                var bundle = await ReadStampedAsync(entry, problems, ct);
                if (bundle.Hash != entry.Hash || bundle.Files.Count != entry.Files)
                {
                    problems.Add($"{label} reads differently from the run's stamp (hash {ReviewBundle.Short(entry.Hash)}, now {ReviewBundle.Short(bundle.Hash)}).");
                    refused = true;
                    continue;
                }

                bundles.Add(bundle.For(repo, stamp.Team));
            }
            catch (CodeHostException ex)
            {
                problems.Add($"{label} could not be read at its stamped commit ({ex.Message}).");
                refused = true;
            }
        }

        return refused ? null : bundles;
    }

    /// <summary>A whole commit id: 40 (SHA-1) or 64 (SHA-256) hex digits.</summary>
    internal static bool IsFullCommit(string? sha) => sha is { Length: 40 or 64 } && sha.All(Uri.IsHexDigit);

    /// <summary>One org, team or facet bundle of a stamp, read again at its stamped commit and folder.</summary>
    private async Task<ReviewBundle> ReadStampedAsync(ReviewConfigBundleEntry entry, List<string> problems, CancellationToken ct)
    {
        var binding = router.Resolve(entry.Host, entry.Repo, null, null, null);
        var (read, facets) = await ReviewBundleReader.ReadAsync(binding.Host, binding.Target, entry.Sha, entry.Path, $"{entry.Kind} {entry.Name}",
            problems, ct);
        return new ReviewBundle(entry.Kind, entry.Name, entry.Host, entry.Repo, entry.Path, entry.Sha, entry.Pinned, entry.Ref, read, facets)
            { Candidate = entry.Candidate == true, Selected = entry.Selected };
    }

    /// <summary>The team's own <c>Review:Layers:Teams</c> entry (by <c>org/team</c> or slug), else the <c>default</c> template entry.</summary>
    internal static ReviewBundleSourceSettings? TeamSource(ReviewLayerSettings layers, string team)
    {
        var slug = team.Contains('/') ? team[(team.IndexOf('/') + 1)..] : team;
        return layers.Teams.FirstOrDefault(t => string.Equals(t.Key, team, StringComparison.OrdinalIgnoreCase)).Value
            ?? layers.Teams.FirstOrDefault(t => string.Equals(t.Key, slug, StringComparison.OrdinalIgnoreCase)).Value
            ?? layers.Teams.FirstOrDefault(t => string.Equals(t.Key, ReviewLayerSettings.DefaultTeam, StringComparison.OrdinalIgnoreCase)).Value;
    }

    /// <summary>A bundle path with <c>{team}</c> (the team's slug), <c>{org}</c> and <c>{facet}</c> filled in.</summary>
    internal static string Template(string? path, string? team = null, string? facet = null)
    {
        var text = path ?? "";
        if (team is not null)
        {
            var slash = team.IndexOf('/');
            text = text.Replace("{team}", slash < 0 ? team : team[(slash + 1)..], StringComparison.Ordinal)
                .Replace("{org}", slash < 0 ? "" : team[..slash], StringComparison.Ordinal);
        }

        if (facet is not null)
            text = text.Replace("{facet}", facet, StringComparison.Ordinal);
        return ReviewBundleLayout.Root(text);
    }

    private static bool SameTeam(string wanted, string team)
    {
        var normalized = ReviewTriggerSnapshot.NormalizeTeam(wanted);
        return normalized is not null ? normalized == team : team.EndsWith("/" + wanted.Trim().ToLowerInvariant(), StringComparison.Ordinal);
    }

    /// <summary>The repo's layer team (GitHub #100, #160) and where it comes from: stored for the repo, else the CODEOWNERS catch-all owner.</summary>
    private async Task<(string? Team, string? Reason)> LayerTeamAsync(Context context, List<string> problems, CancellationToken ct)
    {
        if (triggers is null)
            return (null, null);
        try
        {
            var snapshot = await triggers.GetAsync(ct);
            var layer = await triggers.LayerTeamAsync(snapshot, new ReviewPollingRepo { Host = context.Host, Repo = context.Repo },
                context.RepositoryKey ?? "", ct);
            return layer.Team is { } team && ReviewTriggerSnapshot.NormalizeTeam(team) is { } normalized
                ? (normalized, layer.Source == "explicit" ? "the repo's stored layer team"
                    : layer.Source is { Length: > 0 } location ? $"the repo's layer team: the catch-all owner in {location}" : "the repo's layer team")
                : (null, null);
        }
        catch (CodeHostException ex)
        {
            problems.Add($"The layer team could not be read ({ex.Message}); no team bundle applies.");
            return (null, null);
        }
    }

    /// <summary>GitHub #175: one bundle folder that holds a facet: the facets source's folder for it, or an org/team bundle's <c>facets/&lt;name&gt;/</c>.</summary>
    private sealed record FacetHolder(string Name, ReviewHost Host, string Repo, string Root, string Sha, bool Pinned, string? Ref, string Of,
        string? LayerYaml, bool Shared);

    /// <summary>CARD-2337: the one path bundle a run reads, and the glob named in its <c>Selected</c> line.</summary>
    private sealed record PathWinner(string Name, int Owned, int Total, string Glob);

    /// <summary>
    /// The entry that owns the most changed paths. A path belongs to the longest glob that matches it; equal ownership keeps the
    /// earlier manifest entry. The named glob is the winner's glob that matched the most of its files (a longer glob, then ordinal).
    /// </summary>
    private static PathWinner? ChoosePath(IReadOnlyList<ReviewBundlePathEntry> entries, IReadOnlyList<string> changedPaths)
    {
        if (entries.Count == 0 || changedPaths.Count == 0)
            return null;
        var matchers = entries.Select(entry => entry.Match.Select(glob => (Glob: glob, Matcher: GlobMatcher(glob))).ToArray()).ToArray();
        var owned = new int[entries.Count];
        var hits = new Dictionary<string, int>[entries.Count];
        for (var i = 0; i < entries.Count; i++)
            hits[i] = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var path in changedPaths.Select(changed => changed.Replace('\\', '/').TrimStart('/')))
        {
            var best = -1;
            var bestLength = -1;
            for (var i = 0; i < matchers.Length; i++)
            {
                foreach (var (glob, matcher) in matchers[i])
                {
                    if (glob.Length <= bestLength || !matcher.Match(path).HasMatches)
                        continue;
                    best = i;
                    bestLength = glob.Length;
                }
            }

            if (best < 0)
                continue;
            owned[best]++;
            var winning = matchers[best].Where(candidate => candidate.Matcher.Match(path).HasMatches)
                .OrderByDescending(candidate => candidate.Glob.Length).ThenBy(candidate => candidate.Glob, StringComparer.Ordinal).First();
            hits[best][winning.Glob] = hits[best].GetValueOrDefault(winning.Glob) + 1;
        }

        var winner = -1;
        for (var i = 0; i < owned.Length; i++)
        {
            if (owned[i] > 0 && (winner < 0 || owned[i] > owned[winner]))
                winner = i;
        }

        if (winner < 0)
            return null;
        var named = hits[winner].OrderByDescending(hit => hit.Value).ThenByDescending(hit => hit.Key.Length)
            .ThenBy(hit => hit.Key, StringComparer.Ordinal).First().Key;
        return new PathWinner(entries[winner].Name, owned[winner], changedPaths.Count, named);
    }

    private static Matcher GlobMatcher(string glob)
    {
        var matcher = new Matcher(StringComparison.Ordinal);
        matcher.AddInclude(glob);
        return matcher;
    }
}

/// <summary>
/// GitHub #174: a facet selector that selects nothing on its own (only what a run or eval variant forces). The default is
/// <see cref="ReviewFacetSelector"/> (GitHub #175); this one turns automatic facet selection off where a host wants that.
/// </summary>
public sealed class NoReviewFacetSelector : IReviewFacetSelector
{
    public IReadOnlyList<ReviewFacetChoice> Select(ReviewFacetSelectionContext context) => [];
}
