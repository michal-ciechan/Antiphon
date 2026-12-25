using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Per-session retry ladder for a dead API-error turn (CARD-0072 S5a, spec §D3). Pure: no clock,
/// no database. Deliberately not <see cref="CheckSchedule"/> — its 5-minute rounding floor eats
/// the 1- and 3-minute rungs, and it answers a different question (back off a delegate that might
/// legitimately be busy vs. retry a session structurally proven dead-idle).
///
/// <para>A one-minute first rung against a one-minute sweep means the first retry lands 1–2
/// minutes after the stub. Against a 31-minute silence, acceptable — do not "fix" this floor
/// wondering why the first fire is late.</para>
/// </summary>
public static class ApiErrorRetrySchedule
{
    /// <summary>
    /// Transient / Unknown rungs in minutes: 1, 3, 5, 10, 30, 60, then 60 until
    /// <see cref="TransientParkAfter"/> without a healthy turn.
    /// </summary>
    public static readonly int[] TransientRungsMinutes = [1, 3, 5, 10, 30, 60];

    /// <summary>
    /// Historical 30-minute WallPrompt rung (CARD-0072). CARD-0022 no longer uses this as the
    /// default Wall path: SessionLimit resumes at the parsed reset, ModelCap never nudges.
    /// Kept so a second SessionLimit death on the same recovery row still has a backstop interval.
    /// </summary>
    public const int WallEntryRungMinutes = 30;

    /// <summary>
    /// Delay before attempt <paramref name="attemptNumber"/> (1-based: the first resume is
    /// number 1). NeedsHuman never schedules. Wall enters at the 30-minute rung, then hourly.
    /// Transient and Unknown share 1, 3, 5, 10, 30, 60, then 60; <see cref="TransientIsParked"/> ends them.
    /// </summary>
    public static TimeSpan? Interval(int attemptNumber, ApiErrorClassification classification)
    {
        if (classification == ApiErrorClassification.NeedsHuman)
            return null;

        var n = Math.Clamp(attemptNumber, 1, 200);

        if (classification == ApiErrorClassification.Wall)
            return TimeSpan.FromMinutes(n == 1 ? WallEntryRungMinutes : 60);

        var index = n - 1;
        var minutes = index < TransientRungsMinutes.Length
            ? TransientRungsMinutes[index]
            : TransientRungsMinutes[^1];
        return TimeSpan.FromMinutes(minutes);
    }

    /// <summary>
    /// CARD-0373 S4: a Transient or Unknown ladder gives up once its session has had no healthy
    /// turn for this long. Measured as time, not resumes, because every resume that dies again
    /// is a new stub whose own ladder restarts at one minute (12 resumes in 26 minutes on
    /// f07371c9), so a resume count would be spent in an hour. A day lets a provider outage that
    /// kills every session at once run through a night without giving any of them up.
    /// </summary>
    public static readonly TimeSpan TransientParkAfter = TimeSpan.FromHours(24);

    /// <summary>
    /// CARD-0373 S4 (review D-1): when the session's current run of passing deaths began, or null
    /// while none of our own resumes has died inside it. The run is the Transient and Unknown rows
    /// after the latest of: <see cref="ApiErrorParkWindow.Floor"/> (last healthy turn end or give-up),
    /// the last prompt that is not our resume, and the last row of another class (a usage-limit
    /// wall or a sign-in error is a wait, not a passing death). A resume died inside the run when
    /// one of our resume prompts lies between its first and its latest death.
    /// </summary>
    public static DateTime? TransientDeadSince(
        ApiErrorParkWindow window, IReadOnlyList<(long Sequence, bool IsResume)> prompts)
    {
        var anchor = Math.Max(window.Floor, Math.Max(
            prompts.Where(p => !p.IsResume).Select(p => p.Sequence).DefaultIfEmpty().Max(),
            window.Rows.Where(r => r.Classification is not (ApiErrorClassification.Transient or ApiErrorClassification.Unknown))
                .Select(r => r.StubSequence).DefaultIfEmpty().Max()));
        var run = window.Rows.Where(r => r.StubSequence > anchor).OrderBy(r => r.StubSequence).ToList();
        if (run.Count == 0)
            return null;
        var resumeDied = prompts.Any(p => p.IsResume
            && p.Sequence > run[0].StubSequence && p.Sequence < run[^1].StubSequence);
        return resumeDied ? run[0].DetectedAt : null;
    }

    /// <summary>True once the session has been dead since <paramref name="deadSince"/> for a day.</summary>
    public static bool TransientIsParked(DateTime deadSince, DateTime now) =>
        now - deadSince >= TransientParkAfter;

    /// <summary>
    /// Unknown is Transient with a conservative cap: after this many enqueued resumes, park.
    /// </summary>
    public static bool UnknownIsExhausted(int attemptCount, int cap) =>
        attemptCount >= Math.Max(1, cap);

    /// <summary>
    /// §D8 wall cap: 3 consecutive wall deaths on one session parks it, so a 30-minute nudge at a
    /// five-hour quota wall costs at most three cheap deliveries instead of ten.
    /// </summary>
    public static bool WallIsParked(int consecutiveWallDeaths, int cap) =>
        consecutiveWallDeaths >= Math.Max(1, cap);
}
