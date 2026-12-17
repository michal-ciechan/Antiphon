using System.Globalization;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #308: the round a push waits for under the trigger rule's update debounce, kept on the run. A push of a new head moves the due
/// time to the push plus the debounce, but never past the maximum wait (the first unreviewed push plus <c>updateDebounceMaxSeconds</c>);
/// the same head seen again (a redelivered event, a polling pass, a restart) leaves the time where it is. Any round that starts clears it.
/// </summary>
public static class ReviewPendingRounds
{
    /// <summary>Holds the next round for <paramref name="head"/>, pushed at <paramref name="pushedAt"/>, and returns when it is due.</summary>
    public static DateTime Hold(ReviewRun run, string head, DateTime pushedAt, string? pushedBy, int debounceSeconds, int? maxSeconds)
    {
        if (run.PendingRoundDueAt is { } standing && string.Equals(run.PendingRoundHead, head, StringComparison.OrdinalIgnoreCase))
            return standing;
        // A code host's update time may come without a kind; the columns are timestamptz.
        pushedAt = pushedAt.Kind switch
        {
            DateTimeKind.Local => pushedAt.ToUniversalTime(),
            DateTimeKind.Unspecified => DateTime.SpecifyKind(pushedAt, DateTimeKind.Utc),
            _ => pushedAt,
        };
        var first = run.PendingRoundHead is null ? pushedAt : run.PendingRoundFirstPushAt ?? pushedAt;
        run.PendingRoundPushes = (run.PendingRoundHead is null ? 0 : run.PendingRoundPushes) + 1;
        run.PendingRoundHead = head;
        run.PendingRoundFirstPushAt = first;
        run.PendingRoundLastPushAt = pushedAt;
        run.PendingRoundLastPushBy = string.IsNullOrWhiteSpace(pushedBy) ? null : pushedBy.Trim();
        run.PendingRoundDebounceSeconds = debounceSeconds;
        run.PendingRoundMaxDueAt = maxSeconds is > 0 ? first.AddSeconds(maxSeconds.Value) : null;
        var due = pushedAt.AddSeconds(debounceSeconds);
        run.PendingRoundDueAt = run.PendingRoundMaxDueAt is { } max && max < due ? max : due;
        return run.PendingRoundDueAt.Value;
    }

    /// <summary>
    /// GitHub #308 (follow-up): whether the run already took <paramref name="head"/>: a round started on it (the subject's head moves only
    /// when a round takes a head; an update-only refresh records it as behind instead). A push of that head waits for no round, however
    /// late its event comes.
    /// </summary>
    public static bool Reviewed(ReviewRun run, string? head) =>
        head is { Length: > 0 } && run.Subject?.HeadSha is { Length: > 0 } taken && string.Equals(taken, head, StringComparison.OrdinalIgnoreCase);

    /// <summary>A time left in short units: "3h 12m", "45m", "2d 3h", "under a minute".</summary>
    public static string Remaining(TimeSpan left)
    {
        if (left < TimeSpan.FromMinutes(1))
            return "under a minute";
        var minutes = (long)Math.Ceiling(left.TotalMinutes);
        var (days, hours, mins) = (minutes / 1440, minutes % 1440 / 60, minutes % 60);
        return days > 0 ? (hours > 0 ? $"{days}d {hours}h" : $"{days}d")
            : hours > 0 ? (mins > 0 ? $"{hours}h {mins}m" : $"{hours}h")
            : $"{mins}m";
    }

    /// <summary>A due time for a status line: "15:20 UTC", or "17 Dec 15:20 UTC" when it is not today (UTC).</summary>
    public static string At(DateTime due, DateTime now) =>
        (due.Date == now.Date ? due.ToString("HH:mm", CultureInfo.InvariantCulture)
            : due.ToString("d MMM HH:mm", CultureInfo.InvariantCulture)) + " UTC";

    /// <summary>A round started (or the run finished): nothing is pending any more.</summary>
    public static void Clear(ReviewRun run)
    {
        run.PendingRoundHead = null;
        run.PendingRoundDueAt = null;
        run.PendingRoundMaxDueAt = null;
        run.PendingRoundDebounceSeconds = null;
        run.PendingRoundFirstPushAt = null;
        run.PendingRoundLastPushAt = null;
        run.PendingRoundLastPushBy = null;
        run.PendingRoundPushes = 0;
    }

    /// <summary>
    /// The run's pending round for the API, or null when none is pending, the run is finished, or the held head is the one the run
    /// already took (a hold recorded from a late event before GitHub #308's follow-up; its timer starts nothing).
    /// </summary>
    public static ReviewPendingRoundDto? Dto(ReviewRun run, bool paused) =>
        run.PendingRoundHead is { } head && run.PendingRoundDueAt is { } due && !ReviewRunActivityRule.IsTerminal(run.Status)
        && !Reviewed(run, head)
            ? new ReviewPendingRoundDto(head, run.Subject?.HeadSha is { Length: > 0 } reviewed ? reviewed : null, due, run.PendingRoundMaxDueAt,
                run.PendingRoundDebounceSeconds ?? 0, Math.Max(1, run.PendingRoundPushes), run.PendingRoundLastPushAt, run.PendingRoundLastPushBy,
                paused)
            : null;
}
