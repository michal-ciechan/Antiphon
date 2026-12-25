using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Application.Review.Execution;

/// <summary>
/// GitHub #300: a run parked at a person's gate (approval, human review, merge) reads its required checks too, without waiting on them, so
/// its health badge (GitHub #283), the <c>clean:</c> and <c>checks:</c> queries (GitHub #280) and the team chaser (GitHub #284) see where CI
/// stands. The checks are read when the gate opens, on each check event and refresh, and on a poll when <see cref="Due"/>; they are kept on
/// <c>ReviewRun.ChecksJson</c> as the <c>await-checks</c> wait keeps them (GitHub #282).
/// </summary>
public static class ReviewGateChecks
{
    /// <summary>The checks on <paramref name="head"/> as the run keeps them; with the wait off (<c>WaitForChecks: off</c>) they read <c>off</c>.</summary>
    public static async Task<string> ReadAsync(ICodeHost host, CodeHostTarget target, string baseRef, string head, ReviewChecksWait.Spec spec,
        DateTime now, CancellationToken ct) =>
        ReviewWalk.ToJson(await ReadKeptAsync(host, target, baseRef, head, spec, now, ct));

    /// <summary>GitHub #333: as <see cref="ReadAsync"/>, before the checks are written.</summary>
    public static async Task<ReviewRunChecksDto> ReadKeptAsync(ICodeHost host, CodeHostTarget target, string baseRef, string head,
        ReviewChecksWait.Spec spec, DateTime now, CancellationToken ct)
    {
        var state = spec.Mode == ReviewChecksWait.Off
            ? ReviewChecksWait.Evaluate(null, spec)
            : await ReviewChecksWait.ReadStateAsync(host, target, baseRef, head, spec, ct);
        return ReviewChecksWait.Kept(state, spec, head, now);
    }

    /// <summary>
    /// Whether a poll reads a gated run's checks again: none kept for <paramref name="head"/>, or kept ones still open (pending or failed: a
    /// check can be re-run) read at least <paramref name="refreshMinutes"/> ago. Settled ones (passed, none, off) wait for a push or an event.
    /// </summary>
    public static bool Due(string? checksJson, string head, DateTime now, int refreshMinutes) =>
        Due(ReviewChecksWait.Snapshot(checksJson, head), now, refreshMinutes);

    /// <summary>As <see cref="Due(string?, string, DateTime, int)"/>, for checks already read off the run (null: none kept for the head).</summary>
    public static bool Due(ReviewRunChecksDto? kept, DateTime now, int refreshMinutes) =>
        kept is null || (kept.State is not ("passed" or "none" or "off") && now - kept.ReadAt >= TimeSpan.FromMinutes(Math.Max(1, refreshMinutes)));

    /// <summary>
    /// GitHub #333: the checks of a run behind the PR head (a push that started no round: a bot-round-limit hold, a refused or paused round),
    /// read again so the badge, <c>clean:</c> and the team digest do not stay on an old read (a <c>CI unknown</c> from a read error never
    /// settles): the reviewed head's while they are not settled, and the latest head's beside them (<see cref="ReviewRunChecksDto.Latest"/>).
    /// Only a run that keeps checks, or waits at a person's gate, reads them. Null when nothing is due: the kept checks stand.
    /// </summary>
    public static async Task<string?> ReadBehindAsync(ICodeHost host, CodeHostTarget target, string baseRef, string reviewedHead, string latestHead,
        string? checksJson, bool atGate, ReviewChecksWait.Spec spec, DateTime now, int refreshMinutes, CancellationToken ct)
    {
        if (string.Equals(reviewedHead, latestHead, StringComparison.OrdinalIgnoreCase) || reviewedHead.Length == 0)
            return null;
        var kept = ReviewChecksWait.Snapshot(checksJson, reviewedHead);
        if (kept is null && !atGate)
            return null;
        var latest = kept?.Latest is { } seen && string.Equals(seen.HeadSha, latestHead, StringComparison.OrdinalIgnoreCase) ? seen : null;
        var reviewedDue = Due(kept, now, refreshMinutes);
        var latestDue = Due(latest, now, refreshMinutes);
        if (!reviewedDue && !latestDue)
            return null;
        var reviewed = reviewedDue ? await ReadKeptAsync(host, target, baseRef, reviewedHead, spec, now, ct) : kept!;
        latest = latestDue ? await ReadKeptAsync(host, target, baseRef, latestHead, spec, now, ct) : latest;
        return ReviewWalk.ToJson(reviewed with { Latest = latest });
    }
}
