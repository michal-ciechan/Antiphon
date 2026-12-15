using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// A review delegate task's state columns, as <c>AgentTaskReviewGateway</c> reads them back. GitHub #279: <see cref="DispatchedAt"/> (a
/// session took it) and <see cref="GoalChars"/> (its prompt's length) let a stopped reviewer that reported no usage be estimated.
/// </summary>
public sealed record ReviewTaskRow(Guid Id, AgentTaskStatus Status, string? Result, string? ResultFilePath, string? FailureReason, AgentKind Kind,
    AgentModelLevel Level, string? Model, long InputTokens, long OutputTokens, decimal CostUsd, DateTime CreatedAt, DateTime? CompletedAt,
    DateTime? DispatchedAt = null, int GoalChars = 0);

/// <summary>Where a superseded-reviewer retirement sweep stands: the last task it took, by creation time then id.</summary>
public sealed record ReviewRetirementPosition(DateTime CreatedAt, Guid Id);

/// <summary>
/// CARD-1729 Phase 9, round (d): the reads behind <c>AgentTaskReviewGateway</c>, each in the gateway's own scope. Both
/// reads are untracked.
/// </summary>
public interface IReviewTaskGatewayStore
{
    /// <summary>How many superseded reviewers one retirement batch takes.</summary>
    const int RetirementBatchSize = 20;

    /// <summary>The task <paramref name="taskId"/>'s state, or null.</summary>
    Task<ReviewTaskRow?> ReadAsync(Guid taskId, CancellationToken ct);

    /// <summary>
    /// The next <see cref="RetirementBatchSize"/> live reviewer tasks (of <paramref name="runId"/>, or of any run) whose
    /// node was superseded, oldest first: created by <paramref name="sweepThrough"/> and after <paramref name="sweepAfter"/>
    /// when given.
    /// </summary>
    Task<List<ReviewRetirementPosition>> SupersededReviewersAsync(Guid? runId, DateTime? sweepThrough, ReviewRetirementPosition? sweepAfter,
        CancellationToken ct);
}
