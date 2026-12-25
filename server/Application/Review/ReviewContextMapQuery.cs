using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>GitHub #274: <c>PUT /api/review-context/map/pins</c>: pin or exclude one item of a repository's context map.</summary>
public sealed record ReviewContextMapPinRequest(string? Repo, string? Kind, string? Key, string? Action);

/// <summary>A pinned or excluded map item.</summary>
public sealed record ReviewContextMapPinDto(string Repo, string Kind, string Key, string Action, string SetBy, DateTime CreatedAt);

/// <summary>
/// GitHub #274: reads a repository's context-miss map, and pins or excludes its items. Reading needs instance scope or a grant on every
/// repository name the map holds (its aliases too); a pin or exclude needs an operator or write access to the map's repository.
/// </summary>
public sealed class ReviewContextMapQuery(ReviewReadScope reads, ReviewViewer viewer, IReviewContextReadStore store,
    IOptions<ReviewContextMapSettings> settings, TimeProvider time)
{
    public const int DefaultLimit = 100;
    public const int MaxLimit = 1000;

    public async Task<ReviewContextMapDto> GetAsync(string? repo, string? kind, int? limit, CancellationToken ct)
    {
        var name = RepoOf(repo);
        if (kind is not null && !ReviewContextMap.Kinds.Contains(kind))
            throw new BadRequestException("kind must be file, folder or pattern.");
        if (limit is < 1 or > MaxLimit)
            throw new BadRequestException($"limit must be between 1 and {MaxLimit}.");
        var map = settings.Value;
        var canonical = map.Canonical(name);
        var names = map.Names(canonical);
        await RequireReadAsync(names, ct);
        var now = time.GetUtcNow().UtcDateTime;
        var since = now.AddDays(-map.MaxAgeDays);
        var (fileReads, readsTruncated) = kind == ReviewContextMap.Pattern
            ? ([], false)
            : await store.MapReadsAsync(names, since, map.MaxRows, ct);
        var (searches, searchesTruncated) = kind == ReviewContextMap.File
            ? ([], false)
            : await store.MapSearchesAsync(names, since, map.MaxRows, ct);
        // GitHub #275: the prefetch outcomes lower the files their groups ignored.
        var (prefetches, _) = kind == ReviewContextMap.Pattern
            ? ([], false)
            : await store.MapPrefetchesAsync(names, since, map.MaxRows, ct);
        var items = ReviewContextMap.Items(fileReads, searches, await store.PinsAsync(canonical, ct), map, now, prefetches)
            .Where(i => kind is null || i.Kind == kind).Take(limit ?? DefaultLimit).ToList();
        return new ReviewContextMapDto(canonical, names, map.HalfLifeDays, map.MinPullRequests, since, readsTruncated || searchesTruncated, items);
    }

    public async Task<ReviewContextMapPinDto> SetPinAsync(ReviewContextMapPinRequest request, CancellationToken ct)
    {
        var (canonical, kind, key) = await ItemAsync(request.Repo, request.Kind, request.Key, ct);
        if (request.Action is not (ReviewContextMapPin.Pin or ReviewContextMapPin.Exclude))
            throw new BadRequestException("action must be pin or exclude.");
        var pin = new ReviewContextMapPin
        {
            Id = Guid.NewGuid(), Repo = canonical, Kind = kind, Key = key, Action = request.Action, SetBy = Cut(viewer.Login, 200),
            CreatedAt = time.GetUtcNow().UtcDateTime,
        };
        await store.SetPinAsync(pin, ct);
        return new ReviewContextMapPinDto(pin.Repo, pin.Kind, pin.Key, pin.Action, pin.SetBy, pin.CreatedAt);
    }

    public async Task RemovePinAsync(string? repo, string? kind, string? key, CancellationToken ct)
    {
        var (canonical, itemKind, itemKey) = await ItemAsync(repo, kind, key, ct);
        if (!await store.RemovePinAsync(canonical, itemKind, itemKey, ct))
            throw new NotFoundException("Context map pin", $"{itemKind} {itemKey}");
    }

    private async Task<(string Canonical, string Kind, string Key)> ItemAsync(string? repo, string? kind, string? key, CancellationToken ct)
    {
        var canonical = settings.Value.Canonical(RepoOf(repo));
        if (kind is null || !ReviewContextMap.Kinds.Contains(kind))
            throw new BadRequestException("kind must be file, folder or pattern.");
        var item = kind == ReviewContextMap.Pattern ? key : key?.Trim().Replace('\\', '/').Trim('/');
        if (string.IsNullOrWhiteSpace(item) || item.Length > 1000)
            throw new BadRequestException("key must name the item (at most 1000 characters).");
        await RequireWriteAsync(canonical, ct);
        return (canonical, kind, item);
    }

    private async Task RequireReadAsync(IReadOnlyList<string> names, CancellationToken ct)
    {
        if (reads.HasInstanceScope(viewer))
            return;
        foreach (var name in names)
        {
            if (await reads.GrantedRepositoryKeyAsync(viewer, ReviewHost.GitHub, name, ct) is null)
                throw new NotFoundException("Review repository", names[0]);
        }
    }

    private async Task RequireWriteAsync(string canonical, CancellationToken ct)
    {
        if (reads.IsOperator(viewer))
            return;
        if (await reads.GrantedRepositoryKeyAsync(viewer, ReviewHost.GitHub, canonical, ct) is { } key && viewer.WritableRepositoryKeys?.Contains(key) == true)
            return;
        throw new ForbiddenException("Pinning or excluding a context map item requires an operator or write access to the repository.");
    }

    private static string RepoOf(string? repo)
    {
        var name = repo?.Trim() ?? "";
        var slash = name.IndexOf('/');
        if (name.Length is < 3 or > 256 || slash <= 0 || slash == name.Length - 1 || name.IndexOf('/', slash + 1) >= 0)
            throw new BadRequestException("repo must be owner/name.");
        return name;
    }

    private static string Cut(string value, int max) => value.Length <= max ? value : value[..max];
}
