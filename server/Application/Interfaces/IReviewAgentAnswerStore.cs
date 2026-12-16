using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// GitHub #330: the reviewer answers saved as soon as the CLI returned them (<see cref="ReviewAgentAnswer"/>). A singleton: each call
/// opens its own scope, since reviewers finish on their own threads.
/// </summary>
public interface IReviewAgentAnswerStore
{
    /// <summary>Saves (or replaces) the answer of <see cref="ReviewAgentAnswer.Handle"/>, and prunes answers older than a week.</summary>
    Task SaveAsync(ReviewAgentAnswer answer, CancellationToken ct);

    /// <summary>The saved answer of <paramref name="handle"/>, or null.</summary>
    Task<ReviewAgentAnswer?> FindAsync(string handle, CancellationToken ct);
}
