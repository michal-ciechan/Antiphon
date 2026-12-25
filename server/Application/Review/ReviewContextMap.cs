using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Review;

/// <summary>A run behind a map item: its repository name as reviewed, pull request and when the item was last looked up in it.</summary>
public sealed record ReviewContextMapEvidenceDto(Guid RunId, string Repo, int? PrNumber, DateTime At);

/// <summary>
/// GitHub #274: one item of a repository's context-miss map. <see cref="Kind"/> is <c>file</c>, <c>folder</c> (a file's folder, or a
/// searched directory) or <c>pattern</c> (a grep or glob pattern). <see cref="Score"/> sums, over the distinct pull requests that looked
/// it up, 0.5^(age / half-life) of the latest lookup in each. <see cref="OutsidePackRuns"/> are the runs that looked it up while their pack
/// did not hold it (every search counts), <see cref="HeldRuns"/> those whose pack held it when a reviewer opened it, and
/// <see cref="HeldShare"/> is held runs over runs. <see cref="RepoWide"/>: at least <c>MinPullRequests</c> pull requests.
/// <see cref="Pin"/> is <c>pin</c>, <c>exclude</c> or null. <see cref="Evidence"/> lists the newest runs (at most 10).
/// </summary>
public sealed record ReviewContextMapItemDto(string Kind, string Key, double Score, int PullRequests, int Runs, int Calls, int OutsidePackRuns,
    int HeldRuns, double HeldShare, bool HeldAndUsed, bool RepoWide, IReadOnlyList<string> Groups, DateTime? FirstSeen, DateTime? LastSeen,
    string? Pin, IReadOnlyList<ReviewContextMapEvidenceDto> Evidence)
{
    /// <summary>GitHub #275: run iterations and groups that had the file prefetched (a file only).</summary>
    public int Prefetched { get; init; }

    /// <summary>GitHub #275: of <see cref="Prefetched"/>, those in which the group opened it or cited it; the rest lower the score.</summary>
    public int PrefetchUsed { get; init; }
}

/// <summary>
/// GitHub #274: <c>GET /api/review-context/map</c>. <see cref="Repo"/> is the map's repository and <see cref="Repos"/> every name whose
/// evidence it holds (aliases). <see cref="Truncated"/>: the reads or searches hit <c>MaxRows</c>, so older evidence was left out.
/// </summary>
public sealed record ReviewContextMapDto(string Repo, IReadOnlyList<string> Repos, double HalfLifeDays, int MinPullRequests, DateTime Since,
    bool Truncated, IReadOnlyList<ReviewContextMapItemDto> Items);

/// <summary>
/// GitHub #274: the per-repository context-miss map, from the reviewers' stored reads (GitHub #172) and searches. Evidence is weighted by
/// distinct pull requests (or pinned commit pairs for unnumbered reviews) and by age, with a half-life. A
/// file a pack held that a reviewer still opened stays in the map as held and used. The context plan's history reads the same ranking
/// (<see cref="History"/>).
/// </summary>
public static class ReviewContextMap
{
    public const string File = "file";
    public const string Folder = "folder";
    public const string Pattern = "pattern";

    public static readonly IReadOnlyList<string> Kinds = [File, Folder, Pattern];

    private const int MaxEvidence = 10;
    private const int MaxGroups = 10;

    private sealed record Hit(string Kind, string Key, Guid RunId, string Repo, string PullRequest, int? PrNumber, string Group, int Calls, bool Held,
        bool Outside, string? Decision, DateTime At);

    private sealed record Entry(ReviewContextMapItemDto Item, IReadOnlySet<string> PullRequests, string? Decision);

    /// <summary>
    /// The map's items, ranked: pinned first, excluded last, then by score, pull requests, calls and key. GitHub #275: a file's score is
    /// divided by one plus the decayed prefetches its groups ignored (prefetched, neither opened nor cited), so a file reviewers stop
    /// needing sinks; a used prefetch is a read and already counts.
    /// </summary>
    public static IReadOnlyList<ReviewContextMapItemDto> Items(IEnumerable<ReviewContextMapRead> reads, IEnumerable<ReviewContextMapSearch> searches,
        IReadOnlyList<ReviewContextMapPin> pins, ReviewContextMapSettings settings, DateTime now, IEnumerable<ReviewContextMapPrefetch>? prefetches = null) =>
        Entries(Hits(reads, searches, settings), pins, settings, now, prefetches).Select(e => e.Item).ToList();

    /// <summary>
    /// GitHub #274: the context plan's history for one run iteration: the files of the map (from evidence before this run iteration) that
    /// are repo-wide or were looked up for this same pull request or commit pair, and every pinned file; excluded files and files under an excluded
    /// folder never. Pinned first, then by score; at most <paramref name="limit"/>.
    /// </summary>
    public static IReadOnlyList<ReviewContextReadHistory> History(IEnumerable<ReviewContextMapRead> reads, IReadOnlyList<ReviewContextMapPin> pins,
        ReviewContextMapSettings settings, string repo, int? prNumber, Guid runId, int iteration, DateTime now, int limit, CodeHostRange? range = null)
    {
        if (limit <= 0)
            return [];
        var own = PullRequestKey(settings, repo, prNumber, runId, range);
        var excludedFolders = pins.Where(p => p is { Kind: Folder, Action: ReviewContextMapPin.Exclude }).Select(p => p.Key.TrimEnd('/') + "/").ToList();
        var earlier = reads.Where(r => r.RunId != runId || r.Iteration < iteration);
        return Entries(Hits(earlier, [], settings), pins.Where(p => p.Kind == File).ToList(), settings, now)
            .Where(e => e.Item.Kind == File && e.Item.Pin != ReviewContextMapPin.Exclude
                && !excludedFolders.Any(f => e.Item.Key.StartsWith(f, StringComparison.Ordinal))
                && (e.Item.Pin == ReviewContextMapPin.Pin || e.Item.RepoWide || e.PullRequests.Contains(own)))
            .Take(limit)
            .Select(e => new ReviewContextReadHistory(e.Item.Key, e.Item.Runs, e.Item.Calls, e.Decision)
            {
                PullRequests = e.Item.PullRequests,
                HeldRuns = e.Item.HeldRuns,
                Pinned = e.Item.Pin == ReviewContextMapPin.Pin,
            })
            .ToList();
    }

    /// <summary>GitHub #274: <see cref="History"/> over the store: the map's evidence of the run's repository (aliases included) and its pins.</summary>
    public static async Task<IReadOnlyList<ReviewContextReadHistory>> HistoryAsync(IReviewContextReadStore store, ReviewContextMapSettings settings,
        ReviewRun run, int iteration, DateTime now, int limit, CancellationToken ct)
    {
        if (limit <= 0)
            return [];
        var subject = run.Subject;
        var canonical = settings.Canonical(subject.Repo);
        var (reads, _) = await store.MapReadsAsync(settings.Names(canonical), now.AddDays(-settings.MaxAgeDays), settings.MaxRows, ct);
        return History(reads, await store.PinsAsync(canonical, ct), settings, subject.Repo, subject.PrNumber, run.Id, iteration, now, limit,
            new CodeHostRange(subject.BaseSha, subject.HeadSha));
    }

    /// <summary>GitHub #305: replays count once per numbered PR or pinned change. Keep runs with incomplete pins separate.</summary>
    public static string PullRequestKey(ReviewContextMapSettings settings, string repo, int? prNumber, Guid runId, CodeHostRange? range)
    {
        if (prNumber is { } number)
            return $"{settings.Canonical(repo)}#{number}";
        if (range is null || string.IsNullOrWhiteSpace(range.BaseSha) || string.IsNullOrWhiteSpace(range.HeadSha))
            return $"run:{runId:N}";
        return $"{settings.Canonical(repo)}@{range.BaseSha.Trim().ToLowerInvariant()}...{range.HeadSha.Trim().ToLowerInvariant()}";
    }

    /// <summary>The weight of evidence last seen at <paramref name="at"/>: 0.5^(age in days / half-life).</summary>
    public static double Decay(DateTime now, DateTime at, double halfLifeDays) => Math.Pow(0.5, Math.Max(0, (now - at).TotalDays) / halfLifeDays);

    private static List<Hit> Hits(IEnumerable<ReviewContextMapRead> reads, IEnumerable<ReviewContextMapSearch> searches, ReviewContextMapSettings settings)
    {
        var hits = new List<Hit>();
        foreach (var r in reads)
        {
            var pr = PullRequestKey(settings, r.Repo, r.PrNumber, r.RunId, r.Range);
            var calls = r.Reads + r.Greps;
            hits.Add(new Hit(File, r.Path, r.RunId, r.Repo, pr, r.PrNumber, r.GroupKey, calls, r.InPack, !r.InPack, r.PlanDecision, r.CreatedAt));
            if (FolderOf(r.Path) is { } folder)
                hits.Add(new Hit(Folder, folder, r.RunId, r.Repo, pr, r.PrNumber, r.GroupKey, calls, r.InPack, !r.InPack, null, r.CreatedAt));
        }

        foreach (var s in searches)
        {
            var pr = PullRequestKey(settings, s.Repo, s.PrNumber, s.RunId, s.Range);
            hits.Add(new Hit(Pattern, s.Pattern, s.RunId, s.Repo, pr, s.PrNumber, s.GroupKey, 1, false, true, null, s.CreatedAt));
            if (s.SearchPath is { Length: > 0 } directory)
                hits.Add(new Hit(Folder, directory.TrimEnd('/'), s.RunId, s.Repo, pr, s.PrNumber, s.GroupKey, 1, false, true, null, s.CreatedAt));
        }

        return hits;
    }

    private static IEnumerable<Entry> Entries(List<Hit> hits, IReadOnlyList<ReviewContextMapPin> pins, ReviewContextMapSettings settings, DateTime now,
        IEnumerable<ReviewContextMapPrefetch>? prefetches = null)
    {
        var pinOf = pins.GroupBy(p => (p.Kind, p.Key)).ToDictionary(g => g.Key, g => g.Last().Action);
        var outcomes = (prefetches ?? []).GroupBy(p => p.Path, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.GroupBy(p => (p.RunId, p.Iteration, p.GroupKey)).Select(o => (Used: o.Any(p => p.Used), At: o.Max(p => p.CreatedAt)))
                .ToList(), StringComparer.Ordinal);
        var entries = new List<Entry>();
        foreach (var item in hits.GroupBy(h => (h.Kind, h.Key)))
        {
            var pullRequests = item.Select(h => h.PullRequest).ToHashSet(StringComparer.Ordinal);
            var score = item.GroupBy(h => h.PullRequest)
                .Sum(pr => Math.Pow(0.5, Math.Max(0, (now - pr.Max(h => h.At)).TotalDays) / settings.HalfLifeDays));
            var prefetched = item.Key.Kind == File ? outcomes.GetValueOrDefault(item.Key.Key) ?? [] : [];
            score /= 1 + prefetched.Where(o => !o.Used).Sum(o => Decay(now, o.At, settings.HalfLifeDays));
            var runs = item.GroupBy(h => h.RunId).ToList();
            var held = runs.Count(r => r.Any(h => h.Held));
            var groups = item.GroupBy(h => h.Group, StringComparer.Ordinal).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
                .Take(MaxGroups).Select(g => g.Key).ToList();
            var evidence = runs.Select(r => new ReviewContextMapEvidenceDto(r.Key, r.First().Repo, r.First().PrNumber, r.Max(h => h.At)))
                .OrderByDescending(e => e.At).Take(MaxEvidence).ToList();
            var dto = new ReviewContextMapItemDto(item.Key.Kind, item.Key.Key, Math.Round(score, 4), pullRequests.Count, runs.Count, item.Sum(h => h.Calls),
                runs.Count(r => r.Any(h => h.Outside)), held, runs.Count == 0 ? 0 : Math.Round((double)held / runs.Count, 4), held > 0,
                pullRequests.Count >= settings.MinPullRequests, groups, item.Min(h => h.At), item.Max(h => h.At), pinOf.GetValueOrDefault(item.Key), evidence)
            {
                Prefetched = prefetched.Count,
                PrefetchUsed = prefetched.Count(o => o.Used),
            };
            entries.Add(new Entry(dto, pullRequests, item.MaxBy(h => h.At)!.Decision));
        }

        // A pin or exclude with no evidence in the window is still listed, so it can be seen and removed.
        foreach (var ((kind, key), action) in pinOf.Where(p => entries.All(e => (e.Item.Kind, e.Item.Key) != p.Key)))
            entries.Add(new Entry(new ReviewContextMapItemDto(kind, key, 0, 0, 0, 0, 0, 0, 0, false, false, [], null, null, action, []),
                new HashSet<string>(StringComparer.Ordinal), null));

        return entries
            .OrderBy(e => e.Item.Pin switch { ReviewContextMapPin.Pin => 0, ReviewContextMapPin.Exclude => 2, _ => 1 })
            .ThenByDescending(e => e.Item.Score).ThenByDescending(e => e.Item.PullRequests).ThenByDescending(e => e.Item.Calls)
            .ThenBy(e => e.Item.Kind, StringComparer.Ordinal).ThenBy(e => e.Item.Key, StringComparer.Ordinal);
    }

    private static string? FolderOf(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash > 0 ? path[..slash] : null;
    }
}
