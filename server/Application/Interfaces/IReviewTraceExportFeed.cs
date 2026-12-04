namespace Antiphon.Server.Application.Interfaces;

/// <summary>GitHub #125: a node execution whose completion has committed: the run, the execution and its completion time.</summary>
public sealed record ReviewTraceNodeCompletion(Guid RunId, Guid ExecutionId, DateTime CompletedAt);

/// <summary>GitHub #125: a run that has finished (Merged, Closed or Failed), with the time of its last update.</summary>
public sealed record ReviewTraceRunCompletion(Guid RunId, DateTime UpdatedAt);

/// <summary>
/// GitHub #125: what the OTLP exporter reads to find work. The stored review state is the queue: a node completion is a
/// committed <c>CompletedAt</c>, a finished run a committed terminal status, so nothing is exported before its state change
/// commits, and nothing extra is stored (no migration). Both reads are ordered oldest first.
/// </summary>
public interface IReviewTraceExportFeed
{
    /// <summary>
    /// Up to <paramref name="take"/> node executions completed after <paramref name="after"/> (exclusive) on runs that are open
    /// or were updated after it, oldest completion first.
    /// </summary>
    Task<IReadOnlyList<ReviewTraceNodeCompletion>> CompletedNodesAsync(DateTime after, int take, CancellationToken ct);

    /// <summary>Up to <paramref name="take"/> finished runs last updated after <paramref name="after"/> (exclusive), oldest update first.</summary>
    Task<IReadOnlyList<ReviewTraceRunCompletion>> FinishedRunsAsync(DateTime after, int take, CancellationToken ct);
}
