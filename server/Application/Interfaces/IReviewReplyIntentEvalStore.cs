using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>GitHub #387: the runs of <c>replyIntent</c> eval cases, as the worker that makes their calls takes and finishes them.</summary>
public interface IReviewReplyIntentEvalStore
{
    /// <summary>Queues <paramref name="runs"/>.</summary>
    Task AddAsync(IReadOnlyList<ReviewEvalReplyRun> runs, CancellationToken ct);

    /// <summary>
    /// The oldest queued run, claimed at <paramref name="now"/>, or one claimed before <paramref name="staleBefore"/> and never finished;
    /// null when there is none. Two workers never claim the same run.
    /// </summary>
    Task<ReviewEvalReplyRun?> ClaimNextAsync(DateTime now, DateTime staleBefore, CancellationToken ct);

    /// <summary>
    /// Finishes the claim <paramref name="run"/> holds: its status, result, cost and profile are stored; false when the claim was taken over.
    /// </summary>
    Task<bool> FinishAsync(ReviewEvalReplyRun run, CancellationToken ct);
}

/// <summary>GitHub #387: what a <c>replyIntent</c> case's run holds beside its eval labels.</summary>
public sealed record ReviewEvalReplyRow(string? ResultJson, decimal SavedUsd);
