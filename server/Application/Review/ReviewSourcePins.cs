using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>A decision on a source's upstream commit (GitHub #68).</summary>
public sealed record ReviewSourceDecisionRequest(string ToSha, string? Note = null);

public sealed record ReviewSourcePinEventDto(string SourceName, string Action, string FromSha, string ToSha, string ConfigSha, string Actor, string? Note,
    IReadOnlyList<string> ChangedPaths, DateTime At);

/// <summary>
/// GitHub #68: a watched source's effective pin and the decisions on its upstream commits. Accepting a moved source's
/// upstream commit (from <c>GET /api/review-sources</c>) moves its effective pin there while the configured <c>Sha</c> is
/// unchanged; editing the configured pin starts afresh. Rejecting records the commit so the watcher reports it as rejected
/// instead of moved. Every decision is kept as the audit trail.
/// </summary>
public static class ReviewSourcePins
{
    public const string Accepted = "Accepted";
    public const string Rejected = "Rejected";

    /// <summary>The commit a source is read at: the newest accepted pin for its configured SHA, else the configured SHA.</summary>
    public static string? Effective(ReviewSourceSettings source, IEnumerable<ReviewSourcePinEvent> events) =>
        string.IsNullOrWhiteSpace(source.Sha)
            ? null
            : events.Where(e => e.SourceName == source.Name && e.Action == Accepted && e.ConfigSha == source.Sha.Trim())
                .OrderByDescending(e => e.At).Select(e => e.ToSha).FirstOrDefault() ?? source.Sha.Trim();

    public static bool IsRejected(ReviewSourceSettings source, string fromSha, string upstreamSha, IEnumerable<ReviewSourcePinEvent> events) =>
        events.Any(e => e.SourceName == source.Name && e.Action == Rejected && e.FromSha == fromSha
            && string.Equals(e.ToSha, upstreamSha, StringComparison.OrdinalIgnoreCase));

    public static async Task<Dictionary<string, string>> EffectiveAsync(AppDbContext db, IEnumerable<ReviewSourceSettings> sources, CancellationToken ct)
    {
        var list = sources.Where(s => !string.IsNullOrWhiteSpace(s.Name)).ToList();
        var names = list.Select(s => s.Name).ToList();
        var events = names.Count == 0 ? [] : await db.ReviewSourcePinEvents.AsNoTracking().Where(e => names.Contains(e.SourceName)).ToListAsync(ct);
        return list.Select(s => (s.Name, Sha: Effective(s, events))).Where(p => p.Sha is not null)
            .ToDictionary(p => p.Name, p => p.Sha!, StringComparer.Ordinal);
    }
}

/// <summary>GitHub #68: accept or reject a watched source's upstream commit, and read the decisions. Instance-wide access.</summary>
public sealed class ReviewSourcePinService(
    AppDbContext db,
    ReviewSourceWatcher watcher,
    IOptions<ReviewSettings> settings,
    ReviewViewer viewer,
    ReviewReadScope reads,
    TimeProvider time)
{
    public Task<ReviewSourcePinEventDto> AcceptAsync(string name, ReviewSourceDecisionRequest request, CancellationToken ct) =>
        DecideAsync(name, request, ReviewSourcePins.Accepted, ct);

    public Task<ReviewSourcePinEventDto> RejectAsync(string name, ReviewSourceDecisionRequest request, CancellationToken ct) =>
        DecideAsync(name, request, ReviewSourcePins.Rejected, ct);

    public async Task<IReadOnlyList<ReviewSourcePinEventDto>> HistoryAsync(string name, CancellationToken ct)
    {
        Require();
        return (await db.ReviewSourcePinEvents.AsNoTracking().Where(e => e.SourceName == name).OrderByDescending(e => e.At).ToListAsync(ct))
            .Select(ToDto).ToList();
    }

    private async Task<ReviewSourcePinEventDto> DecideAsync(string name, ReviewSourceDecisionRequest request, string action, CancellationToken ct)
    {
        Require();
        var source = settings.Value.Sources.FirstOrDefault(s => s.Name == name)
            ?? throw new NotFoundException("Review source", name);
        if (string.IsNullOrWhiteSpace(source.Sha) || string.IsNullOrWhiteSpace(source.Ref))
            throw new ConflictException($"Source {name} is not watched: it needs both Sha and Ref.", "review_source_not_watched");
        // The decision is on what the watcher last saw, so a person approves the diff they could read.
        var status = (await watcher.CheckAsync(ct)).FirstOrDefault(s => s.Name == name);
        if (status is not { State: "moved" or "rejected" } || !string.Equals(status.UpstreamSha, request.ToSha?.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new ConflictException($"Source {name} has not moved to {request.ToSha}; check GET /api/review-sources for its upstream commit.",
                "review_source_not_moved");

        var row = new ReviewSourcePinEvent
        {
            Id = Guid.NewGuid(),
            SourceName = name,
            ConfigSha = source.Sha.Trim(),
            FromSha = status.PinnedSha ?? source.Sha.Trim(),
            ToSha = status.UpstreamSha!,
            Action = action,
            Actor = viewer.Login,
            Note = request.Note is { Length: > 2000 } note ? note[..2000] : request.Note,
            ChangedPaths = status.ChangedPaths.ToList(),
            At = time.GetUtcNow().UtcDateTime,
        };
        db.ReviewSourcePinEvents.Add(row);
        await db.SaveChangesAsync(ct);
        await watcher.CheckAsync(ct);
        return ToDto(row);
    }

    private void Require()
    {
        if (!reads.HasInstanceScope(viewer))
            throw new ForbiddenException("Review sources need instance-wide review access.", "review_instance_scope_required");
    }

    private static ReviewSourcePinEventDto ToDto(ReviewSourcePinEvent e) =>
        new(e.SourceName, e.Action, e.FromSha, e.ToSha, e.ConfigSha, e.Actor, e.Note, e.ChangedPaths, e.At);
}
