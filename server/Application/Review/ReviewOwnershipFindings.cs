using Antiphon.Server.Application.Review.Abf;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #362: run-level findings for a review nobody owns. "Could not resolve the owning team" when no owner team resolved after
/// CODEOWNERS and every <c>Review:Owners</c> fallback; "Could not resolve the author" when a service account opened the PR and author
/// resolution (GitHub #346) named no person. They have no file (the summary lists them), are raised by the regex-checks step each round
/// (collate keeps one open finding per check), and that step settles an open one as fixed once the owner or author resolves.
/// <c>Review:Policy:Ownership</c> sets each one's severity (or <c>off</c>), whether it holds the approval bar, and excluded authors.
/// </summary>
public static class ReviewOwnershipFindings
{
    public const string TeamCheck = "ownership/unresolved-team";
    public const string AuthorCheck = "ownership/unresolved-author";

    public static bool IsOwnershipCheck(string? checkId) =>
        string.Equals(checkId, TeamCheck, StringComparison.OrdinalIgnoreCase) || string.Equals(checkId, AuthorCheck, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether the team finding applies: no owner team resolved (owner users alone do not make a team).</summary>
    public static bool TeamUnresolved(ReviewSubject subject) => subject.PrNumber is not null && subject.OwnerTeams.Count == 0;

    /// <summary>Whether the author finding applies: a service account opened the PR and no person was resolved.</summary>
    public static bool AuthorUnresolved(ReviewSubject subject, ReviewOwnershipFlagSettings flag) =>
        subject.PrNumber is not null
        && string.Equals(subject.AuthorResolvedBy, ReviewAuthorResolution.Unknown, StringComparison.OrdinalIgnoreCase)
        && !ReviewAuthorResolution.Matches(Opener(subject), flag.ExcludeAuthors ?? []);

    /// <summary>The findings this round raises for <paramref name="subject"/> under <paramref name="settings"/>.</summary>
    public static IReadOnlyList<AbfFinding> Raise(ReviewSubject subject, ReviewOwnershipSettings? settings, string? ownersSource)
    {
        var ownership = settings ?? new ReviewOwnershipSettings();
        var findings = new List<AbfFinding>();
        if (ownership.Team.EffectiveSeverity is { } teamSeverity && TeamUnresolved(subject))
        {
            var source = string.IsNullOrWhiteSpace(ownersSource) ? "" : $" ({ownersSource})";
            findings.Add(Finding(TeamCheck, teamSeverity, ownership.Team, "Could not resolve the owning team",
                $"No owner team was resolved for the changed paths after CODEOWNERS and every configured fallback{source}, so no team is "
                + "asked to review or approve this pull request and it has no owner in the queue.",
                $"Add a CODEOWNERS line for these paths, such as `/src/payments/ @{Org(subject.Repo)}/<team>`, or configure a "
                + "`Review:Owners` fallback for this repository."));
        }

        if (ownership.Author.EffectiveSeverity is { } authorSeverity && AuthorUnresolved(subject, ownership.Author))
        {
            findings.Add(Finding(AuthorCheck, authorSeverity, ownership.Author, "Could not resolve the author",
                $"The pull request was opened by `{Opener(subject)}`, a service account, and no signal named the person it is for: no "
                + "`Requested by:` line in the body, no `Co-authored-by:` trailer or commit author, and no ticket in the title or branch.",
                "Add a `Requested by: @login` line to the pull request body (or a `Co-authored-by:` trailer, or a ticket key in the title or "
                + "branch); the next round reads it."));
        }

        return findings;
    }

    /// <summary>
    /// Settles this run's open ownership findings whose condition no longer holds (or whose flag is now off) as fixed, with a bot
    /// event that says why. Returns how many were settled.
    /// </summary>
    public static async Task<int> SettleAsync(ReviewWalk walk, ReviewOwnershipSettings? settings, CancellationToken ct)
    {
        var ownership = settings ?? new ReviewOwnershipSettings();
        var subject = walk.Run.Subject;
        var open = await walk.Store.TrackedOpenFindingsWithEventsAsync(walk.Key, [.. ReviewRoundsPolicy.FixCheckStatuses], ct);
        var settled = 0;
        foreach (var finding in open.Where(f => IsOwnershipCheck(f.CheckId)))
        {
            var team = string.Equals(finding.CheckId, TeamCheck, StringComparison.OrdinalIgnoreCase);
            var flag = team ? ownership.Team : ownership.Author;
            var holds = flag.EffectiveSeverity is not null && (team ? TeamUnresolved(subject) : AuthorUnresolved(subject, flag));
            if (holds)
                continue;
            var why = flag.EffectiveSeverity is null
                ? $"Review:Policy:Ownership:{(team ? "UnresolvedTeam" : "UnresolvedAuthor")} is off."
                : team
                    ? $"The owning team now resolves: {string.Join(", ", subject.OwnerTeams)}."
                    : $"The author now resolves: {subject.AuthorLogin} ({subject.AuthorResolvedBy ?? "not a service account"}).";
            finding.Status = ReviewFindingStatus.Fixed;
            finding.UpdatedAt = walk.Now();
            ReviewFixVerifier.AddBotEvent(finding, ReviewFindingAction.Fixed, why, reply: false, walk.Now(), (_, e) => walk.Store.AddFindingEvent(e));
            settled++;
        }

        return settled;
    }

    private static AbfFinding Finding(string check, ReviewSeverity severity, ReviewOwnershipFlagSettings flag, string title, string body,
        string recommendation) =>
        // No file: collate keeps it unlocated (summary only); the anchor is the check id, so a later round's copy matches the open one.
        new(check, check, severity.ToString().ToLowerInvariant(), 1.0, "", check, body, title,
            flag.BlocksApproval ? [] : [ReviewRoundsPolicy.WorthAdviceFlag], null, null, 0, recommendation);

    private static string Opener(ReviewSubject subject) =>
        string.IsNullOrWhiteSpace(subject.OpenedByLogin) ? subject.AuthorLogin : subject.OpenedByLogin;

    private static string Org(string repo) => repo.Split('/')[0];
}
