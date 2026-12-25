using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Review;

/// <summary>GitHub #344: one person ignoring the run's pull request, as the lists and the run page show it.</summary>
public sealed record ReviewIgnoreDto(string Login, string? DisplayName, DateTime At);

/// <summary>When the viewer last had the review open before this visit; null the first time.</summary>
public sealed record ReviewVisitDto(DateTime? LastOpenedAt);

/// <summary>
/// GitHub #344: a person ignores a pull request in their review queue (one row per pull request and person, so new rounds and runs stay
/// ignored). An ignore is in force until <c>Review:Queue:IgnoreUntil</c> says the pull request changed in a way the person should see:
/// <c>forever</c> never, <c>push</c> new commits, <c>gate</c> (the default) a gate opening after the ignore; under push and gate, the
/// person being assigned the open gate or named by its ask too. An ignore no longer in force says why (<see cref="Back"/>) until the person
/// ignores the pull request again or un-ignores it.
/// </summary>
public static class ReviewIgnores
{
    /// <summary>The pull request's key: <c>host:owner/name#number</c>, lower case; a review with no pull request is keyed by its subject.</summary>
    public static string KeyOf(ReviewSubjectDto subject) =>
        subject.PrNumber is { } number ? $"{subject.Host}:{subject.Repo}#{number}".ToLowerInvariant() : $"subject:{subject.Id:D}";

    public static string LoginKey(string login) => login.Trim().TrimStart('@').ToLowerInvariant();

    /// <summary>What the pull request looks like as the person ignores it, for <c>IgnoreUntil</c>.</summary>
    public static ReviewPrIgnore Snapshot(ReviewRunSummaryDto run, string login, string? displayName, DateTime now)
    {
        var key = LoginKey(login);
        return new ReviewPrIgnore
        {
            Id = Guid.NewGuid(), PrKey = KeyOf(run.Subject), Login = key, DisplayName = string.IsNullOrWhiteSpace(displayName) ? null : displayName.Trim(),
            IgnoredAt = now, HeadSha = run.BehindHeadSha ?? run.Subject.HeadSha, GateId = run.OpenGate?.Id,
            WasAssigned = Same(run.OpenGate?.AssigneeLogin, key), WasNamed = run.OpenGate?.AddressedTo.Any(l => Same(l, key)) == true,
        };
    }

    /// <summary>Why the ignore is no longer in force under <paramref name="mode"/> (for "back: ..."), or null while it is.</summary>
    public static string? Back(ReviewPrIgnore ignore, ReviewRunSummaryDto run, string mode)
    {
        if (mode == ReviewQueueSettings.Forever)
            return null;
        var gate = run.OpenGate;
        if (gate is not null && !ignore.WasAssigned && Same(gate.AssigneeLogin, ignore.Login))
            return "you were assigned";
        if (gate is not null && !ignore.WasNamed && gate.AddressedTo.Any(l => Same(l, ignore.Login)))
            return "you were named";
        if (mode == ReviewQueueSettings.Push)
            return ignore.HeadSha is { } head && (run.BehindHeadSha ?? run.Subject.HeadSha) is { Length: > 0 } now
                                                  && !string.Equals(head, now, StringComparison.OrdinalIgnoreCase)
                ? "new commits were pushed"
                : null;
        return gate is not null && gate.Id != ignore.GateId && gate.OpenedAt > ignore.IgnoredAt ? "a new gate opened" : null;
    }

    /// <summary>
    /// Sets each run's ignores: who ignores its pull request now (<see cref="ReviewRunSummaryDto.IgnoredBy"/>, oldest first, and the count),
    /// whether the viewer does, and why the viewer's own ignore came back.
    /// </summary>
    public static void Apply(IEnumerable<ReviewRunSummaryDto> runs, IReadOnlyCollection<ReviewPrIgnore> ignores, string? viewerLogin, string mode)
    {
        var byPr = ignores.ToLookup(i => i.PrKey);
        var viewer = string.IsNullOrWhiteSpace(viewerLogin) ? null : LoginKey(viewerLogin);
        foreach (var run in runs)
        {
            var active = new List<ReviewIgnoreDto>();
            run.IgnoredByMe = false;
            run.IgnoreBack = null;
            foreach (var ignore in byPr[KeyOf(run.Subject)].OrderBy(i => i.IgnoredAt))
            {
                var back = Back(ignore, run, mode);
                var mine = viewer is not null && ignore.Login == viewer;
                if (back is null)
                {
                    active.Add(new ReviewIgnoreDto(ignore.Login, ignore.DisplayName, ignore.IgnoredAt));
                    run.IgnoredByMe |= mine;
                }
                else if (mine)
                {
                    run.IgnoreBack = back;
                }
            }

            run.IgnoredBy = active;
            run.IgnoreCount = active.Count;
        }
    }

    private static bool Same(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b) && LoginKey(a) == LoginKey(b);
}
