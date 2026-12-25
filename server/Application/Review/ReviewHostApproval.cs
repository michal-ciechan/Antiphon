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
/// GitHub #334: current approvals from human owners other than the PR author. Repository association
/// stands in only when the PR has no named owners.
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

    /// <summary>A later dismissal leaves the gate decision and its attribution intact.</summary>
    public static bool DecidedGate(ReviewHostApprovalNote? note) => note is { Action: Approved or Carried };

    /// <summary>Only a current approval can decide an open gate.</summary>
    public static bool Decides(ReviewHostApprovalNote? note) => note is { DismissedAt: null } && DecidedGate(note);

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

    /// <param name="Submission">At an open gate only this review may apply. Opening a gate considers all current approvals.</param>
    public sealed record Input(string Mode, string AuthorLogin, string ReviewedHead, IReadOnlyList<string> OwnerTeams,
        IReadOnlyList<string> OwnerUsers, IReadOnlySet<string> OpenFindingPaths, DateTime Now, ReviewHostReviewHint? Submission = null);

    /// <summary>
    /// An event for a different commit can only flag. A new gate prefers its own head, then a clean ancestor,
    /// otherwise it shows the latest eligible approval. Unverified submissions leave the gate alone.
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
            .Where(a => a.Current && !IsBot(a.Login) && !Same(a.Login, input.AuthorLogin)
                && (input.Submission is not { } review || a.ReviewId == review.ReviewId
                    && Same(a.Login, review.Login) && Same(a.CommitSha, review.CommitSha)))
            .OrderByDescending(a => Same(a.CommitSha, input.ReviewedHead))
            .ThenByDescending(a => a.SubmittedAt)
            .ToList();
        var eligible = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        ReviewHostApprovalNote? older = null;
        foreach (var approval in candidates)
        {
            if (!eligible.TryGetValue(approval.Login, out var may))
                eligible[approval.Login] = may = await MayDecideAsync(host, target, input, approval, ct);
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

            if (input.Submission is not null)
                return Note(approval, Flagged, since?.AheadBy);
            var pathsKnown = input.OpenFindingPaths.Count == 0 || since is { FilesComplete: true };
            if (since is { BehindBy: 0 } && pathsKnown && !input.OpenFindingPaths.Overlaps(ReviewTriggerSnapshot.PathsOf(since.Files)))
                return Note(approval, input.Mode == Approve ? Carried : Flagged, since.AheadBy);
            // A counted Older note describes a finding in the later commits. An incomplete list cannot prove that.
            older ??= Note(approval, Older, pathsKnown ? since?.AheadBy : null);
        }

        return older;

        ReviewHostApprovalNote Note(CodeHostApproval approval, string action, int? commitsSince) =>
            new(approval.Login, approval.ReviewId, approval.CommitSha, approval.SubmittedAt, action, input.ReviewedHead, commitsSince, input.Now);
    }

    private static bool Same(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static async Task<bool> MayDecideAsync(ICodeHost host, CodeHostTarget target, Input input, CodeHostApproval approval,
        CancellationToken ct)
    {
        if (input.OwnerUsers.Count == 0 && input.OwnerTeams.Count == 0)
            return TrustedAssociations.Contains(approval.AuthorAssociation ?? "", StringComparer.OrdinalIgnoreCase);
        if (input.OwnerUsers.Contains(approval.Login, StringComparer.OrdinalIgnoreCase))
            return true;
        if (!host.Capabilities.CanReadTeamMembership)
            return false;

        foreach (var owner in input.OwnerTeams)
        {
            if (ReviewTriggerSnapshot.NormalizeTeam(owner) is not { } team)
                continue;
            var parts = team.Split('/');
            try
            {
                if (await host.IsTeamMemberAsync(target, parts[0], parts[1], approval.Login, ct))
                    return true;
            }
            catch (CodeHostException)
            {
                // Another owning team may still confirm membership.
            }
        }

        return false;
    }
}
