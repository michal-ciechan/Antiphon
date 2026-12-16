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
        DateTime now, CancellationToken ct)
    {
        var state = spec.Mode == ReviewChecksWait.Off
            ? ReviewChecksWait.Evaluate(null, spec)
            : await ReviewChecksWait.ReadStateAsync(host, target, baseRef, head, spec, ct);
        return ReviewChecksWait.Record(state, spec, head, now);
    }

    /// <summary>
    /// Whether a poll reads a gated run's checks again: none kept for <paramref name="head"/>, or kept ones still open (pending or failed: a
    /// check can be re-run) read at least <paramref name="refreshMinutes"/> ago. Settled ones (passed, none, off) wait for a push or an event.
    /// </summary>
    public static bool Due(string? checksJson, string head, DateTime now, int refreshMinutes)
    {
        if (ReviewChecksWait.Snapshot(checksJson, head) is not { } kept)
            return true;
        return kept.State is not ("passed" or "none" or "off") && now - kept.ReadAt >= TimeSpan.FromMinutes(Math.Max(1, refreshMinutes));
    }
}
