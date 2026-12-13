using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;

namespace Antiphon.Server.Application.Review.Layers;

/// <summary>
/// GitHub #177: one parent a bundle is locked to: where it lives, the commit (or Antiphon version) the lock records, the upstream
/// commit now, and the watched layer upstream (GitHub #68, #174) with its state, re-merge proposal gate and whether drift asked for one.
/// </summary>
public sealed record ReviewLayerPinReport(string Parent, string? Repo, string? Path, string? Ref, string? LockedSha)
{
    public string? Version { get; init; }
    public string? UpstreamSha { get; init; }
    public string? Watched { get; init; }
    public string? State { get; init; }
    public int AheadBy { get; init; }
    public string? DraftGate { get; init; }
    public bool ReMergeRequested { get; init; }
}

/// <summary>
/// GitHub #177 point 6: one configured bundle in <c>GET /api/review-layers</c>: where it is read from now, its parents and pins, each
/// override's lock state against the upstream now (<see cref="Items"/>) and the worst of them (<see cref="State"/>). With no override
/// drifted under a touched part or in conflict, <see cref="ProposedLock"/> is the <c>sources.lock</c> Antiphon would write for it now
/// (for a bundle with no lock, or one whose upstream changed only untouched parts), to commit to the bundle repo.
/// </summary>
public sealed record ReviewLayerBundleReport(string Kind, string Name, ReviewHost Host, string Repo, string Path, string? Ref, string? Sha, bool Pinned, string State)
{
    public string? Label { get; init; }
    public string? Hash { get; init; }
    public string? Upstream { get; init; }
    public bool Locked { get; init; }
    public string? SystemVersion { get; init; }
    public IReadOnlyList<ReviewLockMerge> Merges { get; init; } = [];
    public IReadOnlyList<ReviewLayerPinReport> Pins { get; init; } = [];
    public IReadOnlyList<ReviewLayerItemState> Items { get; init; } = [];
    public string? ProposedLock { get; init; }
    public IReadOnlyList<string> Problems { get; init; } = [];
}

/// <summary>GitHub #177 point 6: every configured bundle, its pins, items and drift states, as of <see cref="CheckedAt"/>.</summary>
public sealed record ReviewLayerReport(DateTime CheckedAt, IReadOnlyList<ReviewLayerBundleReport> Bundles, IReadOnlyList<string> Problems);

/// <summary>
/// GitHub #177 points 3 and 6: the layers report. Each configured bundle (the org, each team with its own <c>Review:Layers:Teams</c>
/// entry, each facet of the facets source) is read at its pin or the tip of its ref now, and each of its overrides (prompt patches,
/// workflow overlay, checks patch) is compared, by hash only, with its <c>sources.lock</c>: against Antiphon's defaults for the org,
/// against the org bundle now (over the defaults) for a team or a facet. The watcher runs it on its schedule (GitHub #68 generalised to
/// layers) and keeps the result for <c>GET /api/review-layers</c>; a flagged item asks for the re-merge of its watched upstream.
/// </summary>
public sealed class ReviewLayerReportService(ReviewSettings settings, CodeHostRouter router, ReviewLayerSystem system, ReviewSourceWatcher? watcher,
    TimeProvider time)
{
    public static ReviewLayerReportService Of(IServiceProvider services, ReviewSettings settings, ReviewSourceWatcher? watcher) =>
        new(settings, services.GetRequiredService<CodeHostRouter>(),
            settings.Layers is { IsConfigured: true } ? ReviewLayerSystem.From(services) : ReviewLayerSystem.None, watcher,
            services.GetService<TimeProvider>() ?? TimeProvider.System);

    public async Task<ReviewLayerReport> ReportAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var problems = new List<string>();
        if (settings.Layers is not { IsConfigured: true } layers)
            return new ReviewLayerReport(now, [], []);

        var reports = new List<ReviewLayerBundleReport>();
        var defaults = ReviewLayerUpstream.Of(ReviewLayerLock.SystemParent, new Dictionary<string, string>(), system);
        ReviewBundle? org = null;
        if (layers.Org is { } orgSource && await ReadAsync(ReviewLayerKinds.Org, ReviewLayerKinds.Org, orgSource, ReviewBundleLayout.Root(orgSource.Path), problems, ct)
                is { } orgBundle)
        {
            org = orgBundle;
            reports.Add(Report(org, defaults, null, layers));
        }

        var overOrg = org is null ? defaults : ReviewLayerUpstream.Of(ReviewLayerKinds.Org, org.Files, system);
        foreach (var (team, source) in layers.Teams.Where(t => !string.Equals(t.Key, ReviewLayerSettings.DefaultTeam, StringComparison.OrdinalIgnoreCase)
                     && !(t.Value.Path ?? "").Contains('{', StringComparison.Ordinal)).OrderBy(t => t.Key, StringComparer.Ordinal))
        {
            if (await ReadAsync(ReviewLayerKinds.Team, team, source, ReviewBundleLayout.Root(source.Path), problems, ct) is { } bundle)
                reports.Add(Report(bundle, overOrg, org, layers));
        }

        if (layers.Facets is { } facets)
        {
            foreach (var name in await FacetNamesAsync(facets, problems, ct))
            {
                if (await ReadAsync(ReviewLayerKinds.Facet, name, facets, ReviewLayerResolver.Template(facets.Path, facet: name), problems, ct) is { } bundle)
                    reports.Add(Report(bundle, overOrg, org, layers));
            }
        }

        return new ReviewLayerReport(now, reports, problems);
    }

    private ReviewLayerBundleReport Report(ReviewBundle bundle, ReviewLayerUpstream upstream, ReviewBundle? org, ReviewLayerSettings layers)
    {
        var lockFile = bundle.Lock;
        var problems = new List<string>();
        var requests = watcher?.ReMergeRequests ?? new Dictionary<string, string>();
        var status = watcher?.Status ?? [];
        var pins = new List<ReviewLayerPinReport>();
        foreach (var (parent, pin) in ReviewLayerWatch.ParentPins(bundle.File(ReviewBundleLayout.LayerFile), bundle.File(ReviewBundleLayout.LockFile),
                     bundle.Label, problems).OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            var watched = $"{ReviewLayerWatch.NamePrefix}{bundle.Kind}-{ReviewLayerWatch.Slug(bundle.Name)}-from-{ReviewLayerWatch.Slug(parent)}";
            var watchedStatus = status.FirstOrDefault(s => s.Name == watched);
            pins.Add(new ReviewLayerPinReport(parent, pin.Repo, pin.Path, pin.Ref, pin.Sha)
            {
                Version = pin.Version,
                UpstreamSha = parent == ReviewLayerKinds.Org && org is not null ? org.Sha : watchedStatus?.UpstreamSha,
                Watched = watchedStatus is null ? null : watched,
                State = watchedStatus?.State,
                AheadBy = watchedStatus?.AheadBy ?? 0,
                DraftGate = watchedStatus?.Draft?.Gate,
                ReMergeRequested = requests.ContainsKey(watched),
            });
        }

        // A flagged item asks for the re-merge of the watched upstream of the parent it drifted from. CARD-2338 S3: a keyed file that does not
        // read (here or in the parent) is a problem, and an incomplete comparison proposes no lock.
        var incomplete = new List<string>();
        var items = ReviewLayerDrift.Detect(bundle.Label, bundle.Files, upstream, lockFile, incomplete).Select(item =>
        {
            var parent = ReviewLayerDrift.ParentKind(item.BaseLayer) ?? (upstream.Parent == ReviewLayerLock.SystemParent ? null : upstream.Parent);
            return ReviewDriftStates.Flags(item.State) && parent is not null && bundle.Kind is ReviewLayerKinds.Org or ReviewLayerKinds.Team
                ? item with { ReMerge = $"{ReviewLayerWatch.NamePrefix}{bundle.Kind}-{ReviewLayerWatch.Slug(bundle.Name)}-from-{ReviewLayerWatch.Slug(parent)}" }
                : item;
        }).ToList();
        problems.AddRange(incomplete);

        string? proposed = null;
        if (incomplete.Count == 0 && items.Count > 0 && !items.Any(i => ReviewDriftStates.Flags(i.State))
            && items.Any(i => i.State is ReviewDriftStates.Unlocked or ReviewDriftStates.DriftedClean))
        {
            var (lockItems, texts) = ReviewLayerDrift.Lock(bundle.Files, upstream);
            var parents = new Dictionary<string, ReviewBundlePin>(ReviewLayerWatch.ParentPins(bundle.File(ReviewBundleLayout.LayerFile),
                bundle.File(ReviewBundleLayout.LockFile), bundle.Label, []), StringComparer.Ordinal)
            {
                [ReviewLayerLock.SystemParent] = new ReviewBundlePin(null, null, null, null) { Version = Services.AntiphonVersion.Sha },
            };
            if (org is not null && bundle.Kind != ReviewLayerKinds.Org && layers.Org is { } orgSource)
                parents[ReviewLayerKinds.Org] = new ReviewBundlePin(orgSource.Repo.Trim(), ReviewBundleLayout.Root(orgSource.Path), orgSource.Ref, org.Sha);
            proposed = new ReviewLayerLock(parents, lockItems, lockFile.Merges, new Dictionary<string, string>(), texts).Write();
        }

        return new ReviewLayerBundleReport(bundle.Kind, bundle.Name, bundle.Host, bundle.Repo, bundle.Root, bundle.Ref, bundle.Sha, bundle.Pinned,
            ReviewDriftStates.Worst(items.Select(i => i.State)))
        {
            Label = bundle.Label,
            Hash = bundle.Hash,
            Upstream = org is not null && bundle.Kind != ReviewLayerKinds.Org ? $"{org.Label} over the system defaults" : "the system defaults",
            Locked = !lockFile.IsEmpty,
            SystemVersion = lockFile.SystemVersion,
            Merges = lockFile.Merges,
            Pins = pins,
            Items = items,
            ProposedLock = proposed,
            Problems = problems,
        };
    }

    private async Task<ReviewBundle?> ReadAsync(string kind, string name, ReviewBundleSourceSettings source, string root, List<string> problems,
        CancellationToken ct)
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
            var (files, facets) = await ReviewBundleReader.ReadAsync(resolved.Binding.Host, resolved.Binding.Target, resolved.Sha, root, $"{kind} {name}", problems, ct);
            return new ReviewBundle(kind, name, source.Host, source.Repo.Trim(), root, resolved.Sha, resolved.Pinned, source.Ref, files, facets);
        }
        catch (CodeHostException ex)
        {
            problems.Add($"{kind} {name}: {source.Repo}:{root}@{ReviewBundle.Short(resolved.Sha)} could not be read ({ex.Message}).");
            return null;
        }
    }

    private async Task<IReadOnlyList<string>> FacetNamesAsync(ReviewBundleSourceSettings source, List<string> problems, CancellationToken ct)
    {
        var template = ReviewBundleLayout.Root(source.Path);
        var at = template.IndexOf("{facet}", StringComparison.Ordinal);
        if (at < 0)
            return [];
        var folder = template[..at].TrimEnd('/');
        var resolved = await ReviewSources.ResolveAsync(router, new ReviewSourceSettings
        {
            Name = "layer:facet/*", Host = source.Host, Repo = source.Repo, Path = template, Sha = source.Sha, Ref = source.Ref, Mode = ReviewLayerWatch.LayerMode,
        }, problems, ct);
        if (resolved is null)
            return [];
        try
        {
            var prefix = folder.Length == 0 ? "" : folder + "/";
            return (await resolved.Binding.Host.ListFilesAsync(resolved.Binding.Target, resolved.Sha, folder, ct))
                .Where(p => p.StartsWith(prefix, StringComparison.Ordinal)).Select(p => p[prefix.Length..])
                .Where(rest => rest.IndexOf('/') > 0).Select(rest => rest[..rest.IndexOf('/')])
                .Where(ReviewLayerSettings.IsFacetName).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
                .Take(ReviewLayerResolver.MaxFacets).ToList();
        }
        catch (CodeHostException ex)
        {
            problems.Add($"the facets source {source.Repo}:{folder} could not be listed ({ex.Message}).");
            return [];
        }
    }
}
