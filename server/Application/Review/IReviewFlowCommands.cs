using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #237: the <c>flow &lt;name&gt;</c> PR command as the review poller applies it. FlowService implements it in the
/// server, so the review engine does not reference the flows.
/// </summary>
public interface IReviewFlowCommands
{
    /// <summary>Sets the PR's flow to <paramref name="name"/> as <paramref name="by"/> and returns the reply: what the PR
    /// follows now, or the flows it could follow (a blank name only reports).</summary>
    Task<string> CommandAsync(ReviewHost host, string repo, int prNumber, string? name, string by, CancellationToken ct);
}
