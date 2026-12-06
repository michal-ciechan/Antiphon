using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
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

/// <summary>GitHub #174: the bundles a run reads, in layer order (org, team, facets, repo), and the stamp recorded on it.</summary>
public sealed record ReviewResolvedLayers(IReadOnlyList<ReviewBundle> Bundles, ReviewConfigBundleStamp? Stamp)
{
    public static readonly ReviewResolvedLayers None = new([], null);

    /// <summary>Each layer's workflow overlay, in layer order: the stack applied over the effective default graph.</summary>
    public IReadOnlyList<(string Layer, string Yaml)> WorkflowOverlays => Bundles
        .Select(b => (b.Label, Yaml: b.File(ReviewBundleLayout.WorkflowFile)))
        .Where(o => o.Yaml is not null).Select(o => (o.Label, o.Yaml!)).ToList();
}

/// <summary>
/// GitHub #174: resolves the layer stack of one run: system defaults and the org/instance layer (today's instance settings and
/// files, then <c>Review:Layers:Org</c>), the repo's layer team (the team policy layers and trigger rules use: GitHub #100, #160)
/// from <c>Review:Layers:Teams</c>, the facets <see cref="IReviewFacetSelector"/> picks (none by default; selection is GitHub #175),
/// the repo's <c>.antiphon/review/</c> at the base SHA, then the run's and eval variant's candidates. Bundles are read through the
/// code host's file reads at a pinned commit, or at the commit a floating ref resolves to now (GitHub #67's source machinery), and
/// the run is stamped with exactly what was read, so its later steps read the same commits.
/// </summary>
public sealed class ReviewLayerResolver(
    IOptions<ReviewSettings> settings,
    CodeHostRouter router,
    ReviewTriggerSnapshot? triggers = null,
    IReviewFacetSelector? facetSelector = null,
    ILogger<ReviewLayerResolver>? logger = null)
{
    /// <summary>What a resolution reads: the run's repo, base, changed paths, an explicit team (else the repo's layer team) and eval candidates.</summary>
    public sealed record Context(ReviewHost Host, string Repo, string? RepositoryKey, int? PrNumber, string? BaseRef, string? HeadRef, string? BaseSha,
        IReadOnlyList<string> ChangedPaths, string? Team = null, IReadOnlyList<ReviewBundleOverride>? Overrides = null);

    public async Task<ReviewResolvedLayers> ResolveAsync(Context context, CancellationToken ct)
    {
        var layers = settings.Value.Layers ?? new ReviewLayerSettings();
        var overrides = (context.Overrides ?? []).Where(o => !o.IsEmpty && o.Problem() is null).ToList();
        if (!layers.IsConfigured && overrides.Count == 0)
            return ReviewResolvedLayers.None;

        var problems = new List<string>();
        var bundles = new List<ReviewBundle>();

        // Org: above the instance's own settings and files.
        var orgCandidate = overrides.FirstOrDefault(o => o.Kind == ReviewLayerKinds.Org);
        if ((orgCandidate is null ? layers.Org : orgCandidate.Over(layers.Org)) is { } org)
            await AddAsync(ReviewLayerKinds.Org, ReviewLayerKinds.Org, org, ReviewBundleLayout.Root(org.Path), orgCandidate is not null, "the org layer");

        // Team: the repo's layer team.
        string? team = null;
        var teamCandidate = overrides.FirstOrDefault(o => o.Kind == ReviewLayerKinds.Team);
        if (layers.Teams.Count > 0 || teamCandidate is not null)
        {
            team = context.Team is { } given ? ReviewTriggerSnapshot.NormalizeTeam(given) : await LayerTeamAsync(context, problems, ct);
            if (team is null)
                problems.Add("The repo has no layer team; no team bundle applies.");
            else
            {
                if (teamCandidate?.Name is { Length: > 0 } wanted && !SameTeam(wanted, team))
                    teamCandidate = null;
                var source = TeamSource(layers, team);
                if ((teamCandidate is null ? source : teamCandidate.Over(source)) is { } teamSource)
                    await AddAsync(ReviewLayerKinds.Team, team, teamSource, Template(teamSource.Path, team: team), teamCandidate is not null,
                        context.Team is null ? $"the repo's layer team {team}" : $"team {team}");
                else
                    problems.Add($"Team {team} has no bundle (no Review:Layers:Teams entry for it and no '{ReviewLayerSettings.DefaultTeam}').");
            }
        }

        // Facets: none unless a selector picks them (GitHub #175) or an eval candidate names one.
        var available = bundles.SelectMany(b => b.FacetNames).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var choices = (facetSelector?.Select(new ReviewFacetSelectionContext(context.Repo, context.ChangedPaths, available)) ?? []).ToList();
        foreach (var candidate in overrides.Where(o => o.Kind == ReviewLayerKinds.Facet && !choices.Any(c => c.Name == o.Name!.Trim())))
            choices.Add(new ReviewFacetChoice(candidate.Name!.Trim(), "eval candidate"));
        foreach (var choice in choices)
        {
            var candidate = overrides.FirstOrDefault(o => o.Kind == ReviewLayerKinds.Facet && o.Name!.Trim() == choice.Name);
            if ((candidate is null ? layers.Facets : candidate.Over(layers.Facets)) is { } facetSource)
                await AddAsync(ReviewLayerKinds.Facet, choice.Name, facetSource, Template(facetSource.Path, facet: choice.Name), candidate is not null,
                    $"facet {choice.Name}: {choice.Reason}");
            else if (bundles.LastOrDefault(b => b.FacetNames.Contains(choice.Name)) is { } parent)
                await ReadAsync(ReviewLayerKinds.Facet, choice.Name, parent.Host, parent.Repo,
                    (parent.Root.Length == 0 ? "" : parent.Root + "/") + ReviewBundleLayout.FacetsFolder + choice.Name, parent.Sha, parent.Pinned, parent.Ref,
                    false, $"facet {choice.Name} of {parent.Label}: {choice.Reason}");
            else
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
                    var files = await ReviewBundleReader.ReadNamedAsync(binding.Host, binding.Target, baseSha, ReviewBundleLayout.RepoRoot,
                        ReviewBundleLayout.RepoOnlyFiles, ct);
                    if (files.Count > 0)
                        bundles.Add(new ReviewBundle(ReviewLayerKinds.Repo, context.Repo, context.Host, context.Repo, ReviewBundleLayout.RepoRoot, baseSha,
                            true, null, files, []) { Selected = "the repo's .antiphon/review at the base SHA" });
                }
            }
            catch (CodeHostException ex)
            {
                problems.Add($"repo {ReviewBundleLayout.RepoRoot}@{ReviewBundle.Short(baseSha)} could not be read ({ex.Message}); the repo bundle was left out.");
            }
        }

        if (problems.Count > 0)
            logger?.LogInformation("Review layers for {Repo}: {Problems}", context.Repo, string.Join("; ", problems));
        return new ReviewResolvedLayers(bundles, ReviewConfigBundleStamp.Of(bundles, team, choices, problems));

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
                bundles.Add(new ReviewBundle(kind, name, host, repo, root, sha, pinned, reference, files, facets) { Candidate = candidate, Selected = why });
            }
            catch (CodeHostException ex)
            {
                problems.Add($"{kind} {name}: {repo}:{root}@{ReviewBundle.Short(sha)} could not be read ({ex.Message}); the layer was left out.");
            }
        }
    }

    /// <summary>
    /// The run's bundles again, at the commits its stamp recorded: the org, team and facet bundles as stamped, and the repo bundle at
    /// <paramref name="baseSha"/> (the iteration's base, as the repo's checks are read). A bundle that cannot be read is reported.
    /// </summary>
    public async Task<IReadOnlyList<ReviewBundle>> LoadAsync(ReviewConfigBundleStamp stamp, CodeHostBinding run, string baseSha, List<string> problems,
        CancellationToken ct)
    {
        var bundles = new List<ReviewBundle>();
        foreach (var entry in stamp.Bundles)
        {
            try
            {
                if (entry.Kind == ReviewLayerKinds.Repo)
                {
                    if (!run.Host.Capabilities.CanReadFiles || baseSha.Length == 0)
                        continue;
                    var files = await ReviewBundleReader.ReadNamedAsync(run.Host, run.Target, baseSha, ReviewBundleLayout.RepoRoot,
                        ReviewBundleLayout.RepoOnlyFiles, ct);
                    bundles.Add(new ReviewBundle(entry.Kind, entry.Name, entry.Host, entry.Repo, entry.Path, baseSha, true, null, files, [])
                        { Selected = entry.Selected });
                    continue;
                }

                var binding = router.Resolve(entry.Host, entry.Repo, null, null, null);
                var (read, facets) = await ReviewBundleReader.ReadAsync(binding.Host, binding.Target, entry.Sha, entry.Path, $"{entry.Kind} {entry.Name}",
                    problems, ct);
                var bundle = new ReviewBundle(entry.Kind, entry.Name, entry.Host, entry.Repo, entry.Path, entry.Sha, entry.Pinned, entry.Ref, read, facets)
                    { Candidate = entry.Candidate == true, Selected = entry.Selected };
                if (bundle.Hash != entry.Hash)
                    problems.Add($"{bundle.Label} reads differently from intake (hash {ReviewBundle.Short(entry.Hash)}, now {ReviewBundle.Short(bundle.Hash)}).");
                bundles.Add(bundle);
            }
            catch (CodeHostException ex)
            {
                problems.Add($"{entry.Kind} {entry.Name}@{ReviewBundle.Short(entry.Sha)} could not be read ({ex.Message}); the layer was left out.");
            }
        }

        return bundles;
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

    private async Task<string?> LayerTeamAsync(Context context, List<string> problems, CancellationToken ct)
    {
        if (triggers is null)
            return null;
        try
        {
            var snapshot = await triggers.GetAsync(ct);
            var layer = await triggers.LayerTeamAsync(snapshot, new ReviewPollingRepo { Host = context.Host, Repo = context.Repo },
                context.RepositoryKey ?? "", ct);
            return layer.Team is { } team ? ReviewTriggerSnapshot.NormalizeTeam(team) : null;
        }
        catch (CodeHostException ex)
        {
            problems.Add($"The layer team could not be read ({ex.Message}); no team bundle applies.");
            return null;
        }
    }
}

/// <summary>GitHub #174: the default facet selector: no facet applies until GitHub #175 adds the selection rules.</summary>
public sealed class NoReviewFacetSelector : IReviewFacetSelector
{
    public IReadOnlyList<ReviewFacetChoice> Select(ReviewFacetSelectionContext context) => [];
}
