using System.Collections.Concurrent;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

public sealed partial class ReviewTriggerSnapshot(
    IServiceScopeFactory scopes, IOptions<ReviewPollingSettings> polling, IOptions<ReviewTriggerRuleSettings> defaults,
    TimeProvider time, ILogger<ReviewTriggerSnapshot> logger, ILocalStore? store = null, BackgroundCosts? costs = null) : BackgroundService
{
    private readonly SemaphoreSlim _reload = new(1, 1);
    private readonly ConcurrentDictionary<(ReviewHost, string), string> _configuredIds = new();
    private readonly object _seenGate = new();
    private Dictionary<(string Id, DateTimeOffset Bucket), ReviewSeenRepository> _seen = [];
    private Snapshot? _current;

    internal void ObserveSeen(string id, string name, string? owner, bool prEvent)
    {
        var now = time.GetUtcNow();
        var bucket = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMinute));
        lock (_seenGate)
        {
            var key = (id, bucket);
            var prior = _seen.GetValueOrDefault(key);
            _seen[key] = new(id, name, owner ?? Owner(name), now, bucket, (prior?.PrEvents ?? 0) + (prEvent ? 1 : 0));
        }
    }

    internal async Task FlushSeenAsync(CancellationToken ct)
    {
        Dictionary<(string Id, DateTimeOffset Bucket), ReviewSeenRepository> batch;
        lock (_seenGate)
        {
            batch = _seen;
            _seen = [];
        }
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>().FlushSeenAsync(
                batch.Values.ToArray(), time.GetUtcNow().AddDays(-7), ct);
        }
        catch
        {
            lock (_seenGate)
            {
                foreach (var (key, row) in batch)
                {
                    var latest = _seen.GetValueOrDefault(key);
                    _seen[key] = latest is null ? row : latest with { PrEvents = latest.PrEvents + row.PrEvents };
                }
            }
            throw;
        }
    }
    private long _trackingVersion;
    private long _loadedTrackingVersion = -1;

    public void TrackingChanged() => Interlocked.Increment(ref _trackingVersion);
    private DateTimeOffset _prunedAt = DateTimeOffset.MinValue;

    public async Task<Snapshot> GetAsync(CancellationToken ct) =>
        Volatile.Read(ref _current) is { } current && Volatile.Read(ref _loadedTrackingVersion) == Volatile.Read(ref _trackingVersion)
            ? current : await ReloadAsync(ct, initializeOnly: true);

    public void Identify(ReviewPollingRepo repo, string repositoryId) =>
        _configuredIds[(repo.Host, repo.Repo.Trim().ToLowerInvariant())] = repositoryId;

    public async Task<Snapshot> ReloadAsync(CancellationToken ct, bool initializeOnly = false)
    {
        await _reload.WaitAsync(ct);
        try
        {
            var version = Volatile.Read(ref _trackingVersion);
            if (initializeOnly && _current is { } current && _loadedTrackingVersion == version)
                return current;
            await using var scope = scopes.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>();
            var dbRepos = await store.RepositoriesAsync(ct);
            var rules = await store.RulesAsync(ct);
            if (await ReconcileSelectorsAsync(store, dbRepos, rules, ct))
                dbRepos = await store.RepositoriesAsync(ct);
            var tracked = await store.TrackedAsync(time.GetUtcNow() - ReviewTriggerCoverage.Retention, ct);
            var next = new Snapshot(dbRepos, rules, tracked);
            Volatile.Write(ref _current, next);
            Volatile.Write(ref _loadedTrackingVersion, version);
            return next;
        }
        finally
        {
            _reload.Release();
        }
    }

    public IReadOnlyList<ReviewTriggerRepository> Repositories(Snapshot snapshot)
    {
        var rows = snapshot.Repositories.ToDictionary(r => r.RepositoryId, StringComparer.Ordinal);
        foreach (var repo in ReviewPollingState.ConfiguredRepositories(polling.Value))
        {
            if (_configuredIds.TryGetValue((repo.Host, repo.Repo.Trim().ToLowerInvariant()), out var id)
                && !HasEnrollment(rows.GetValueOrDefault(id)))
                rows[id] = WithConfigurationEnrollment(rows.GetValueOrDefault(id), repo, id);
        }
        return rows.Values.ToArray();
    }

    public ReviewTriggerRepository? FindByName(Snapshot snapshot, ReviewHost host, string name)
    {
        var row = snapshot.ByName(host, name);
        if (HasEnrollment(row) || !_configuredIds.TryGetValue((host, name.Trim().ToLowerInvariant()), out var id))
            return row;
        var byId = snapshot.ById(id);
        return HasEnrollment(byId) ? byId : WithConfigurationEnrollment(byId, new() { Host = host, Repo = name }, id);
    }

    public IEnumerable<ReviewPollingRepo> PollingRepositories(Snapshot snapshot)
    {
        var configured = ReviewPollingState.ConfiguredRepositories(polling.Value).ToArray();
        foreach (var repo in configured)
        {
            var known = FindByName(snapshot, repo.Host, repo.Repo);
            if (!HasEnrollment(known) || (known!.Enrolled && known.FullName.Equals(repo.Repo.Trim(), StringComparison.OrdinalIgnoreCase)))
                yield return repo;
        }
        foreach (var repo in snapshot.Repositories.Where(r => r.Enrolled))
        {
            if (!configured.Any(c => c.Host == repo.Host && c.Repo.Trim().Equals(repo.FullName, StringComparison.OrdinalIgnoreCase)))
                yield return new ReviewPollingRepo { Host = repo.Host, Repo = repo.FullName };
        }
    }

    public bool CommandsOnUnenrolledRepos(Snapshot snapshot) => InstanceSettings(snapshot).CommandsOnUnenrolledRepos == true;

    /// <summary>GitHub #307: the instance rule's teams whose GitHub review requests count as a request of the bot.</summary>
    public IReadOnlyList<string> ReviewRequestTeams(Snapshot snapshot) => InstanceSettings(snapshot).ReviewRequestTeams ?? [];

    /// <summary>GitHub #351: a listed team's request counts without the posting login being a member.</summary>
    public bool ReviewRequestTeamsNeedMembership(Snapshot snapshot) =>
        InstanceSettings(snapshot).ReviewRequestTeamsMembership != ReviewRequestTeamsMembershipModes.NotRequired;

    private ReviewTriggerRuleSettings InstanceSettings(Snapshot snapshot) =>
        ReviewTriggerResolver.Decide(false, ReviewTrackedState.None, new("", false, "", [], ""),
            ReviewTriggerEvent.Review, Rules(snapshot, new ReviewPollingRepo(), "", "")).Effective;

    internal string? ConfiguredName(string id) =>
        ReviewPollingState.ConfiguredRepositories(polling.Value).FirstOrDefault(repo =>
            _configuredIds.TryGetValue((repo.Host, repo.Repo.Trim().ToLowerInvariant()), out var key) && key == id)?.Repo.Trim();

    public bool IsEventEnrolled(Snapshot snapshot, string repositoryId)
    {
        var row = snapshot.ById(repositoryId);
        return HasEnrollment(row) ? row!.Enrolled : ConfiguredName(repositoryId) is not null;
    }

    public bool IsEnrolled(Snapshot snapshot, string repositoryId, ReviewPollingRepo repo)
    {
        var row = snapshot.ById(repositoryId);
        return HasEnrollment(row) ? row!.Enrolled : FindConfigured(repo, repositoryId) is not null;
    }

    internal static bool HasEnrollment(ReviewTriggerRepository? row) =>
        row is { Enrolled: true } or { EnrolledAt: not null } or { EnrolledBy: not null };

    public IReadOnlyList<ReviewTriggerRule> Rules(Snapshot snapshot, ReviewPollingRepo repo, string repositoryId, string author)
    {
        var owner = Owner(repo.Repo);
        var layerTeam = EffectiveLayerTeam(snapshot, repositoryId).Team;
        var rules = new List<ReviewTriggerRule>
        {
            new(Guid.Empty, new(ReviewTriggerScope.Instance, "default", "configuration"), defaults.Value),
        };
        if (FindConfigured(repo, repositoryId) is { } configured)
            rules.Add(ConfigRule(configured, repositoryId));
        var row = snapshot.ById(repositoryId);
        rules.AddRange(snapshot.Rules.Where(r => r.Settings.Selector is null || r.Settings.Selector.Matches(row, layerTeam))
            .Where(r => r.Origin.Scope switch
        {
            ReviewTriggerScope.Instance => true,
            ReviewTriggerScope.Org => r.Origin.Key.Equals(owner, StringComparison.OrdinalIgnoreCase),
            ReviewTriggerScope.Team => r.Origin.Key == layerTeam && AppliesAsLayer(r),
            ReviewTriggerScope.Repo => r.Origin.Key == repositoryId,
            ReviewTriggerScope.User => r.Origin.Key.Equals(author, StringComparison.OrdinalIgnoreCase)
                || r.Settings.AppliesTo?.Contains("owners") == true,
            _ => false,
        }).Select(r => r.Origin.Scope == ReviewTriggerScope.Repo
            ? r with { Origin = r.Origin with { DisplayName = repo.Repo } }
            : r.Origin.Scope == ReviewTriggerScope.Team ? r with { IsLayerTeam = true }
            : r.Origin.Scope == ReviewTriggerScope.User
                ? r with { OwnerOnly = !r.Origin.Key.Equals(author, StringComparison.OrdinalIgnoreCase) } : r));
        if (row?.RepoFile is { Triggers: not null } file)
            rules.Add(RepoFileRule(repositoryId, repo.Repo, file));
        return rules;
    }

    public ReviewTriggerRuleSettings EffectiveSettings(Snapshot snapshot, ReviewPollingRepo repo, string repositoryId) =>
        ReviewTriggerResolver.Decide(IsEnrolled(snapshot, repositoryId, repo), ReviewTrackedState.None,
            new("", false, "", [], ""), ReviewTriggerEvent.Other, Rules(snapshot, repo, repositoryId, "")).Effective;

    public ReviewTriggerOutcome InheritedSettings(Snapshot snapshot, ReviewTriggerScope scope, string key)
    {
        var repository = scope == ReviewTriggerScope.Repo ? Repositories(snapshot).FirstOrDefault(r => r.RepositoryId == key) : null;
        var repo = repository is null
            ? new ReviewPollingRepo { Repo = scope is ReviewTriggerScope.Org or ReviewTriggerScope.Team ? Owner(key) + "/" : "" }
            : new ReviewPollingRepo { Host = repository.Host, Repo = repository.FullName };
        return ResolveSettings(Rules(snapshot, repo, repository?.RepositoryId ?? "", "")
            .Where(r => r.Origin.Scope < scope || (r.Origin.Scope == scope && r.Origin.Source == "configuration"
                && snapshot.Rules.Any(current => current.Origin.Scope == scope && current.Origin.Key == key))));
    }

    /// <summary>
    /// GitHub #397: the rules of the other layers behind <see cref="InheritedSettings"/>, in the order they apply. An enrolled repo's
    /// policy file comes last: it applies after the repo's own rule.
    /// </summary>
    public IReadOnlyList<ReviewTriggerRule> InheritedLayers(Snapshot snapshot, ReviewTriggerScope scope, string key, ReviewTriggerOutcome inherited)
    {
        var repository = scope == ReviewTriggerScope.Repo ? Repositories(snapshot).FirstOrDefault(r => r.RepositoryId == key) : null;
        return repository is not null && snapshot.ById(key)?.RepoFile is { Triggers: not null } file
            && IsEnrolled(snapshot, key, new ReviewPollingRepo { Host = repository.Host, Repo = repository.FullName })
                ? [.. inherited.Contributions, RepoFileRule(key, repository.FullName, file)]
                : inherited.Contributions;
    }

    private static ReviewTriggerOutcome ResolveSettings(IEnumerable<ReviewTriggerRule> rules) =>
        ReviewTriggerResolver.Decide(false, ReviewTrackedState.None, new("", false, "", [], ""), ReviewTriggerEvent.Other, rules);

    public ReviewTriggerRule? ConfiguredRule(ReviewTriggerScope scope, string key)
    {
        if (scope == ReviewTriggerScope.Instance)
            return defaults.Value == new ReviewTriggerRuleSettings()
                ? null : new(Guid.Empty, new(scope, "default", "configuration"), defaults.Value);
        var repo = ReviewPollingState.ConfiguredRepositories(polling.Value).FirstOrDefault(r =>
            _configuredIds.TryGetValue((r.Host, r.Repo.Trim().ToLowerInvariant()), out var id) && id == key);
        return scope == ReviewTriggerScope.Repo && repo is not null ? ConfigRule(repo, key) : null;
    }

    public async Task DiscoverConfiguredAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var router = scope.ServiceProvider.GetRequiredService<CodeHostRouter>();
        foreach (var repo in ReviewPollingState.ConfiguredRepositories(polling.Value))
        {
            if (_configuredIds.ContainsKey((repo.Host, repo.Repo.Trim().ToLowerInvariant())))
                continue;
            try
            {
                var binding = router.Resolve(repo.Host, repo.Repo.Trim(), null, null, null);
                var metadata = await binding.Host.GetRepositoryMetadataAsync(binding.Target, ct);
                var identity = metadata?.Identity ?? await binding.Host.GetRepositoryIdentityAsync(binding.Target, ct);
                if (identity is null)
                    continue;
                Identify(repo, identity.Key);
                if (metadata is { } details)
                    await ObserveMetadataAsync(await GetAsync(ct), new(repo.Host, identity.Key, repo.Repo, Owner(repo.Repo), false,
                        Metadata: details.Metadata), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not resolve configured review repository {Repo}", repo.Repo);
            }
        }
    }

    private ReviewPollingRepo? FindConfigured(ReviewPollingRepo repo, string repositoryId)
    {
        var configured = ReviewPollingState.ConfiguredRepositories(polling.Value).Where(r => r.Host == repo.Host);
        return configured.FirstOrDefault(r =>
            _configuredIds.TryGetValue((r.Host, r.Repo.Trim().ToLowerInvariant()), out var id) && id == repositoryId);
    }

    public static string Owner(string repo) => repo.Split('/')[0].Trim();

    private static ReviewTriggerRepository WithConfigurationEnrollment(ReviewTriggerRepository? seen, ReviewPollingRepo repo, string id) =>
        new(repo.Host, id, repo.Repo.Trim(), Owner(repo.Repo), true, LastEventAt: seen?.LastEventAt,
            PrEvents7d: seen?.PrEvents7d ?? 0, Source: "configuration", LayerTeam: seen?.LayerTeam,
            Metadata: seen?.Metadata, RepoFile: seen?.RepoFile);

    internal static ReviewTriggerRule ConfigRule(ReviewPollingRepo repo, string id) =>
        new(Guid.Empty, new(ReviewTriggerScope.Repo, id, "configuration", DisplayName: repo.Repo), new()
        {
            BaseBranches = repo.BaseBranches.Count > 0 ? repo.BaseBranches : null,
            IncludeDrafts = repo.ConfiguredIncludeDrafts, SkipLabels = repo.SkipLabels is null ? null : repo.EffectiveSkipLabels,
            RequireLabel = repo.RequireLabel,
            IncludePaths = repo.IncludePaths.Count > 0 ? repo.IncludePaths : null,
            ExcludePaths = repo.ExcludePaths.Count > 0 ? repo.ExcludePaths : null,
            PathMatch = repo.ConfiguredPathMatch,
        });

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(60), time);
        do
        {
            try
            {
                using var passCost = costs?.Start(nameof(ReviewTriggerSnapshot));
                await FlushSeenAsync(stoppingToken);
                await ReloadAsync(stoppingToken);
                await DiscoverConfiguredAsync(stoppingToken);
                if (await WarmEnrollmentLayerTeamsAsync(await GetAsync(stoppingToken), stoppingToken))
                    await ReloadAsync(stoppingToken);
                var now = time.GetUtcNow();
                var current = await GetAsync(stoppingToken);
                var enrolled = Repositories(current).Where(r => r.Enrolled).ToArray();
                foreach (var repo in enrolled)
                {
                    var target = new ReviewPollingRepo { Host = repo.Host, Repo = repo.FullName };
                    if (current.Rules.Any(rule => !rule.Deleted && rule.Origin.Scope == ReviewTriggerScope.Team
                        && AppliesAsLayer(rule)))
                        await LayerTeamAsync(current, target, repo.RepositoryId, stoppingToken);
                    current = await RefreshRepoFileAsync(current, target, repo.RepositoryId, stoppingToken);
                }
                var enrolledIds = enrolled.Select(repo => repo.RepositoryId).ToHashSet();
                foreach (var run in current.TrackedRuns.DistinctBy(run => run.RepositoryId))
                    if (!enrolledIds.Contains(run.RepositoryId))
                        current = await RefreshRepoFileAsync(current, new() { Repo = run.Repo }, run.RepositoryId, stoppingToken);
                if (now - _prunedAt >= TimeSpan.FromHours(1))
                {
                    PruneFileCaches(current);
                    await using var scope = scopes.CreateAsyncScope();
                    var store = scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>();
                    while (await store.PruneAsync(now - ReviewTriggerCoverage.Retention, stoppingToken) > 0) { }
                    _prunedAt = now;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Review trigger snapshot refresh failed");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public sealed class Snapshot(IReadOnlyList<ReviewTriggerRepository> repositories, IReadOnlyList<ReviewTriggerRule> rules,
        IReadOnlyList<ReviewTrackedPr> tracked)
    {
        private readonly Dictionary<string, ReviewTriggerRepository> _byId = repositories.ToDictionary(r => r.RepositoryId, StringComparer.Ordinal);
        private readonly HashSet<string> _trackedIds = tracked.Select(run => run.RepositoryId).ToHashSet(StringComparer.Ordinal);
        private readonly Dictionary<(string RepositoryId, int Pr), ReviewTrackedPr> _trackedPrs =
            tracked.ToDictionary(r => (r.RepositoryId, r.Pr));
        private readonly ILookup<(string RepositoryId, string Branch), ReviewTrackedPr> _trackedBases =
            tracked.ToLookup(r => (r.RepositoryId, r.BaseRef));

        public IReadOnlyList<ReviewTriggerRepository> Repositories { get; } = repositories;
        public IReadOnlyList<ReviewTriggerRule> Rules { get; } = rules;
        public IReadOnlyList<ReviewTrackedPr> TrackedRuns { get; } = tracked;
        public IReadOnlyDictionary<(string RepositoryId, int Pr), ReviewTrackedState> Tracked { get; } =
            tracked.ToDictionary(r => (r.RepositoryId, r.Pr), r => r.State);

        public ReviewTriggerRepository? ById(string id) => _byId.GetValueOrDefault(id);

        public ReviewTriggerRepository? ByName(ReviewHost host, string name) =>
            Repositories.FirstOrDefault(r => r.Host == host && r.FullName.Equals(name, StringComparison.OrdinalIgnoreCase));

        internal bool HasTrackedRuns(string id) => _trackedIds.Contains(id);

        internal IReadOnlyList<ReviewTrackedPr> RelevantRuns(string id, int? pr, string? branch, string? headSha = null, int? workerPr = null)
        {
            // A check names a commit and may also hint at a PR that has moved since the check ran.
            bool MatchesCheck(ReviewTrackedPr run) => run.RepositoryId == id && run.State == ReviewTrackedState.Open
                && (run.Pr == pr || string.Equals(run.HeadSha, headSha, StringComparison.OrdinalIgnoreCase));

            if (workerPr is { } worker)
            {
                if (!_trackedPrs.TryGetValue((id, worker), out var current))
                    return [];
                var matches = branch is not null ? current.BaseRef == branch
                    : headSha is { Length: > 0 } ? MatchesCheck(current) : worker == pr;
                return matches ? [current] : [];
            }

            if (branch is not null)
                return _trackedBases[(id, branch)].ToArray();
            if (headSha is { Length: > 0 })
                return TrackedRuns.Where(MatchesCheck).ToArray();
            return pr is { } number && _trackedPrs.TryGetValue((id, number), out var run) ? [run] : [];
        }
    }
}
