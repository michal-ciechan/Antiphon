using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// GitHub #303: a cap that blocked something or crossed a warning threshold. <see cref="Blocked"/> marks a refused start (counted on an
/// open notice); <see cref="Repo"/>, <see cref="Pr"/> and <see cref="RunId"/> name it.
/// </summary>
public sealed record ReviewCapHit(string CapKind, string Scope, string Key, string Label, string Event, string Threshold, string Window,
    DateTime? WindowStart, DateTime? WindowEnd, decimal? Limit, decimal Used, DateTime At)
{
    public string? Repo { get; init; }
    public int? Pr { get; init; }
    public Guid? RunId { get; init; }
    public bool Blocked { get; init; }
}

/// <summary>GitHub #303: a PR a trigger budget refused on its day (its latest refused head).</summary>
public sealed record ReviewCapSkippedPr(string RepositoryId, string Repo, int Pr, string HeadSha, DateTimeOffset At);

/// <summary>GitHub #303: the closing of a reached notice: the PRs it skipped and the refused starts, for <c>review.cap.reset</c>.</summary>
public sealed record ReviewCapReset(IReadOnlyList<ReviewCapSkippedPr> Skipped, DateTime At);

/// <summary>GitHub #303: automatic-review cap notices and their <c>review.cap.*</c> events (outbox, with Kafka review events on).</summary>
public interface IReviewCapNoticeStore
{
    /// <summary>
    /// Opens the notice for <paramref name="hit"/> with its <c>review.cap.reached</c> or <c>review.cap.warning</c> event, unless one is
    /// open for the same cap, window, event and threshold: then a blocked hit counts on that one and null comes back.
    /// </summary>
    Task<ReviewCapNotice?> OpenAsync(ReviewCapHit hit, CancellationToken ct);

    Task<IReadOnlyList<ReviewCapNotice>> OpenNoticesAsync(CancellationToken ct);

    Task<ReviewCapNotice?> FindAsync(Guid id, CancellationToken ct);

    /// <summary>Closes a notice; with <paramref name="reset"/> (a reached notice) the <c>review.cap.reset</c> event goes out.</summary>
    Task CloseAsync(Guid id, DateTime at, ReviewCapReset? reset, CancellationToken ct);

    Task MarkNotifiedAsync(Guid id, DateTime at, CancellationToken ct);

    /// <summary>The PRs a trigger budget of <paramref name="scope"/> and <paramref name="key"/> refused on <paramref name="day"/> (UTC).</summary>
    Task<IReadOnlyList<ReviewCapSkippedPr>> SkippedAsync(string scope, string key, DateOnly day, CancellationToken ct);
}
