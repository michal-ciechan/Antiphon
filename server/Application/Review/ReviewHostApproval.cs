using System.Globalization;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Execution;

namespace Antiphon.Server.Application.Review;

/// <summary>GitHub #334: a <c>pull_request_review</c> event that approved a head, or dismissed a review.</summary>
public sealed record ReviewHostReviewHint(string ReviewId, string Login, string State, string? CommitSha, string Action, string? AuthorAssociation)
{
    public bool Dismissed => Action == "dismissed";
}

/// <summary>
/// GitHub #334: a person's approval on the code host seen at a gate, and what it did there (<see cref="ReviewHostApproval.Approved"/>,
/// <see cref="ReviewHostApproval.Carried"/>, <see cref="ReviewHostApproval.Flagged"/> or <see cref="ReviewHostApproval.Older"/>).
/// </summary>
/// <param name="ReviewedHead">The head the gate is for.</param>
/// <param name="CommitsSince">Commits from the approved head to <paramref name="ReviewedHead"/>; null when they could not be counted.</param>
public sealed record ReviewHostApprovalNote(string Login, string? ReviewId, string? CommitSha, DateTime SubmittedAt, string Action,
    string ReviewedHead, int? CommitsSince, DateTime SeenAt)
{
    /// <summary>When the code host reported the review dismissed.</summary>
    public DateTime? DismissedAt { get; init; }
}

/// <summary>
/// GitHub #334: a person's approval on the code host as a gate input (<c>Review:Policy:AcceptHostApproval</c>). An approval counts when its
/// author may decide the gate: not a bot, not the PR author (unless the policy lets the author decide), and a member of one of the PR's
/// owning teams (or one of its code-owner logins). With no owners, or owners whose membership the host cannot read, the author's
/// association with the repository (owner, member or collaborator) stands in.
/// </summary>
public static class ReviewHostApproval
{
    public const string Approve = "approve";
    public const string Flag = "flag";
    public const string Ignore = "ignore";

    public static readonly IReadOnlyList<string> Modes = [Approve, Flag, Ignore];

    /// <summary>The approval was of the reviewed head and decided the gate.</summary>
    public const string Approved = "approved";

    /// <summary>The approval was of an earlier head whose later commits hold no open finding, and decided the gate.</summary>
    public const string Carried = "carried";

    /// <summary>The approval is shown on the gate only (<see cref="Flag"/>, or the gate could not take it).</summary>
    public const string Flagged = "flagged";

    /// <summary>The approval was of an earlier head whose later commits hold open findings, or could not be compared: shown only.</summary>
    public const string Older = "older";

    private static readonly string[] TrustedAssociations = ["OWNER", "MEMBER", "COLLABORATOR"];

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The configured mode; unset is <see cref="Flag"/> (GitHub #333: a person still clicks, the approval is shown).</summary>
    public static string Mode(string? configured) => configured ?? Flag;

    /// <summary>The policy check: a known mode.</summary>
    public static IEnumerable<string> Problems(string prefix, string? mode)
    {
        if (mode is not null && !Modes.Contains(mode, StringComparer.Ordinal))
            yield return $"{prefix}:AcceptHostApproval '{mode}' is not {string.Join(", ", Modes)}.";
    }

    /// <summary>Whether the approval decides the gate (it was not only shown, and has not been dismissed).</summary>
    public static bool Decides(ReviewHostApprovalNote? note) => note is { Action: Approved or Carried, DismissedAt: null };

    public static string Serialize(ReviewHostApprovalNote note) => JsonSerializer.Serialize(note, Json);

    public static ReviewHostApprovalNote? Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            return JsonSerializer.Deserialize<ReviewHostApprovalNote>(json, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static bool IsBot(string login) => login.EndsWith("[bot]", StringComparison.OrdinalIgnoreCase);

    /// <summary>How a decision by this approval reads after the approver's name: <c> on GitHub (review 9)</c>.</summary>
    public static string Via(ReviewHostApprovalNote note, string host = "GitHub") =>
        $" on {host}" + (note.ReviewId is { Length: > 0 } id ? $" (review {id})" : "");

    /// <summary>
    /// The approval in a sentence, without a leading capital: <c>approved on GitHub by `dana` at `abc1234` (review 9)</c>, with the commits
    /// since and a dismissal when there are any.
    /// </summary>
    public static string Describe(ReviewHostApprovalNote note, string host = "GitHub")
    {
        var text = (Decides(note) ? "approved" : "already approved") + $" on {host} by {ReviewSummaryRenderer.Literal(note.Login)}";
        if (note.CommitSha is { Length: > 0 } sha)
            text += $" at `{ReviewIntake.Short(sha)}`";
        if (note.ReviewId is { Length: > 0 } id)
            text += $" (review {id})";
        if (note.CommitsSince is > 0 and var since)
        {
            var commits = since == 1 ? "1 commit" : $"{since.ToString(CultureInfo.InvariantCulture)} commits";
            text += note.Action switch
            {
                Carried => $"; the {commits} since hold no open finding",
                Older => $"; {commits} since, with open findings in them",
                _ => $"; {commits} since",
            };
        }
        else if (note.Action == Older)
            text += "; not the reviewed head";
        if (note.DismissedAt is not null)
            text += "; that review was dismissed";
        return text;
    }

    /// <summary><see cref="Describe"/> as a sentence: capitalised, with a full stop.</summary>
    public static string Sentence(ReviewHostApprovalNote note, string host = "GitHub")
    {
        var text = Describe(note, host);
        return $"{char.ToUpperInvariant(text[0])}{text[1..]}.";
    }

    /// <param name="Owners">The PR's owning teams (<c>org/team</c>) and code-owner logins.</param>
    /// <param name="OpenFindingPaths">The files the run's open findings are on.</param>
    /// <param name="PreferReviewId">An event's review, tried first among approvals of the same head.</param>
    public sealed record Input(string Mode, string AuthorLogin, bool AuthorMayDecide, string ReviewedHead, IReadOnlyList<string> Owners,
        IReadOnlySet<string> OpenFindingPaths, DateTime Now, string? PreferReviewId = null);

    /// <summary>
    /// The approval that applies to a gate for <see cref="Input.ReviewedHead"/>: one of that head (approve or flag), else one of an earlier
    /// head that is an ancestor of it with no open finding in the files changed since (approve or flag, the same way), else the latest
    /// other approval, shown as <see cref="Older"/>. Null when the mode is <see cref="Ignore"/>, the approvals cannot be read, or no
    /// approval is from a person who may decide the gate.
    /// </summary>
    public static async Task<ReviewHostApprovalNote?> EvaluateAsync(ICodeHost host, CodeHostTarget target, Input input, CancellationToken ct)
    {
        if (input.Mode == Ignore || input.ReviewedHead.Length == 0)
            return null;
        IReadOnlyList<CodeHostApproval> approvals;
        try
        {
            approvals = await host.ListApprovalsAsync(target, ct);
        }
        catch (CodeHostException)
        {
            return null;
        }

        var candidates = approvals
            .Where(a => a.Current && !IsBot(a.Login)
                && (input.AuthorMayDecide || !string.Equals(a.Login, input.AuthorLogin, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(a => Same(a.CommitSha, input.ReviewedHead))
            .ThenByDescending(a => input.PreferReviewId is not null && a.ReviewId == input.PreferReviewId)
            .ThenByDescending(a => a.SubmittedAt)
            .ToList();
        var eligible = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        ReviewHostApprovalNote? older = null;
        foreach (var approval in candidates)
        {
            if (!eligible.TryGetValue(approval.Login, out var may))
                eligible[approval.Login] = may = await MayDecideAsync(host, target, input.Owners, approval, ct);
            if (!may)
                continue;
            if (Same(approval.CommitSha, input.ReviewedHead))
                return Note(approval, input.Mode == Approve ? Approved : Flagged, 0);
            if (approval.CommitSha is not { Length: > 0 } commit)
            {
                older ??= Note(approval, Older, null);
                continue;
            }

            CodeHostComparison? since = null;
            try
            {
                since = await host.CompareAsync(target, commit, input.ReviewedHead, ct);
            }
            catch (CodeHostException)
            {
            }

            if (since is { BehindBy: 0 } && !since.Files.Any(f => input.OpenFindingPaths.Contains(f.Path)))
                return Note(approval, input.Mode == Approve ? Carried : Flagged, since.AheadBy);
            older ??= Note(approval, Older, since?.AheadBy);
        }

        return older;

        ReviewHostApprovalNote Note(CodeHostApproval approval, string action, int? commitsSince) =>
            new(approval.Login, approval.ReviewId, approval.CommitSha, approval.SubmittedAt, action, input.ReviewedHead, commitsSince, input.Now);
    }

    private static bool Same(string? a, string b) => a is { Length: > 0 } && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A member of an owning team, or a code-owner login. Owners whose membership cannot be read (or none at all) leave the decision to the
    /// approver's association with the repository.
    /// </summary>
    private static async Task<bool> MayDecideAsync(ICodeHost host, CodeHostTarget target, IReadOnlyList<string> owners, CodeHostApproval approval,
        CancellationToken ct)
    {
        var answered = false;
        foreach (var owner in owners)
        {
            if (ReviewTriggerSnapshot.NormalizeTeam(owner) is { } team)
            {
                if (!host.Capabilities.CanReadTeamMembership)
                    continue;
                var parts = team.Split('/');
                try
                {
                    if (await host.IsTeamMemberAsync(target, parts[0], parts[1], approval.Login, ct))
                        return true;
                    answered = true;
                }
                catch (CodeHostException)
                {
                }
            }
            else if (owner.Trim().TrimStart('@') is { Length: > 0 } login)
            {
                if (string.Equals(login, approval.Login, StringComparison.OrdinalIgnoreCase))
                    return true;
                answered = true;
            }
        }

        return !answered && TrustedAssociations.Contains(approval.AuthorAssociation ?? "", StringComparer.OrdinalIgnoreCase);
    }
}
