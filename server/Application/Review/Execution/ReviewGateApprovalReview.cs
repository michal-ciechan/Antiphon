using System.Text;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review.Execution;

/// <summary>
/// GitHub #343: a person's Approve at a gate and the code host's approving-review rule. <c>Review:Policy:GateApprovePostsReview</c>
/// <c>review</c> has the bot post an approving review naming the person; the merge gate says when the base branch still needs an approving
/// review before Merge can work; and a merge refused for want of one says so on the run and the PR.
/// </summary>
public static partial class ReviewGateApprovalReview
{
    public const string None = "none";
    public const string Review = "review";

    public static readonly IReadOnlyList<string> Modes = [None, Review];

    /// <summary>The configured mode; unset is <see cref="None"/> (the status only).</summary>
    public static string Mode(string? configured) => configured ?? None;

    /// <summary>The policy check: a known mode.</summary>
    public static IEnumerable<string> Problems(string prefix, string? mode)
    {
        if (mode is not null && !Modes.Contains(mode, StringComparer.Ordinal))
            yield return $"{prefix}:GateApprovePostsReview '{mode}' is not {string.Join(" or ", Modes)}.";
    }

    /// <summary>The approving review's body: who approved, at which gate, the run, and why the gate asked a person.</summary>
    public static string Body(string gate, string by, string via, string? url, IReadOnlyList<string> reasons)
    {
        var text = new StringBuilder("Approved in Antiphon by ").Append(ReviewSummaryRenderer.Literal(by)).Append(via)
            .Append(" at the ").Append(gate);
        if (url is not null)
            text.Append(" ([view the review in Antiphon](<").Append(url).Append(">))");
        text.Append('.');
        if (reasons.Count > 0)
        {
            text.Append("\n\nThe gate asked a person because:");
            foreach (var reason in reasons)
                text.Append("\n- ").Append(ReviewSummaryRenderer.Literal(reason));
        }

        return text.Append('\n').ToString();
    }

    /// <summary>
    /// Posts the approving review for a person's Approve at an approval or review gate when the repo's policy says <c>review</c>: at the
    /// reviewed head only, and never when the bot already approved that head. Returns what happened (<c>posted</c>, or why not), or null
    /// when the policy posts none. A refusal from the code host is reported, never thrown: the gate's approval stands.
    /// </summary>
    public static async Task<string?> PostAsync(ReviewWalk walk, ReviewGateKind kind, string by, string via, IReadOnlyList<string> reasons,
        CancellationToken ct)
    {
        var run = walk.Run;
        if (kind is not (ReviewGateKind.ApprovalGate or ReviewGateKind.ReviewGate)
            || Mode(walk.Policy.ForRepo(run.Subject.Repo).Policy.GateApprovePostsReview) != Review)
            return null;
        if (!walk.Host.Capabilities.CanApprove || run.Subject.PrNumber is null)
            return "not posted: the code host cannot approve a pull request";
        if (run.DryRun)
            return "not posted: dry run";

        var logger = walk.Services.GetRequiredService<ILogger<ReviewWalkLog>>();
        try
        {
            var pr = await walk.Host.GetPullRequestAsync(walk.Binding.Target, ct);
            if (!string.Equals(pr.HeadSha, walk.HeadSha, StringComparison.OrdinalIgnoreCase))
                return $"not posted: the head moved from the reviewed {ReviewIntake.Short(walk.HeadSha)} to {ReviewIntake.Short(pr.HeadSha)}";
            if (await walk.Host.FindApprovalAsync(walk.Binding.Target, walk.HeadSha, ct) is not null)
                return $"not posted: the bot already approved {ReviewIntake.Short(walk.HeadSha)}";
            var url = ReviewRunUrl.Create(walk.Services.GetRequiredService<IOptions<ReviewSettings>>().Value.PublicBaseUrl, run.Id);
            await walk.Host.ApproveAsync(walk.Binding.Target, walk.HeadSha, Body(GateLabel(kind), by, via, url, reasons), ct);
            logger.LogInformation("Review run {RunId}: posted the approving review for {By}'s approval at the {Gate} at {Head}",
                run.Id, by, GateLabel(kind), ReviewIntake.Short(walk.HeadSha));
            return "posted";
        }
        catch (CodeHostException ex)
        {
            logger.LogWarning("Review run {RunId}: the approving review for {By}'s gate approval was not posted: {Reason}", run.Id, by, ex.Message);
            return $"not posted: {ex.Message}";
        }
    }

    /// <summary>
    /// The merge gate's note when the base branch requires approving reviews the PR does not have yet; null when nothing is required,
    /// it is met, or the host cannot tell (a failed read is logged, never a failed gate).
    /// </summary>
    public static async Task<string?> UnmetAsync(ReviewWalk walk, CancellationToken ct)
    {
        try
        {
            return Unmet(walk.Run.Subject.Host.ToString(),
                await walk.Host.GetReviewRequirementAsync(walk.Binding.Target, walk.Run.Subject.BaseRef, ct));
        }
        catch (CodeHostException ex)
        {
            walk.Services.GetRequiredService<ILogger<ReviewWalkLog>>().LogWarning(
                "Review run {RunId}: could not read whether the base branch requires an approving review: {Reason}", walk.Run.Id, ex.Message);
            return null;
        }
    }

    /// <summary>The note for <paramref name="need"/> when it is not met; null otherwise.</summary>
    public static string? Unmet(string host, CodeHostReviewRequirement? need)
    {
        if (need is null || need.Satisfied)
            return null;
        var count = Math.Max(1, need.RequiredApprovals);
        var reviews = count == 1 ? "1 approving review" : $"{count} approving reviews";
        var owners = need.CodeOwners ? ", a code owner among them," : "";
        var link = need.Url is { Length: > 0 } url ? $" ({url})" : "";
        return $"{host} still needs {reviews} from someone with write access{owners} before it will merge{link}: approve on {host}, or set "
            + $"Review:Policy:GateApprovePostsReview to {Review} so a gate approval posts one; Merge here fails until then";
    }

    /// <summary>Whether a code host's merge refusal says the PR lacks a required approving review (GitHub's 405).</summary>
    public static bool NeedsApprovingReview(string? message) => message is not null && ApprovingReviewRequired().IsMatch(message);

    /// <summary>What a merge refused for want of an approving review says on the run and the PR.</summary>
    public static string MergeRefusal(string host, string detail) =>
        $"{host} needs an approving review before it merges ({detail.Trim().TrimEnd('.')}); approve on {host}, or set "
        + $"Review:Policy:GateApprovePostsReview to {Review} so a gate approval posts one";

    private static string GateLabel(ReviewGateKind kind) => kind == ReviewGateKind.ReviewGate ? "review gate" : "approval gate";

    [GeneratedRegex(@"approving reviews? (?:is|are) required", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ApprovingReviewRequired();
}
