using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

// The rows below are projected by member initialisation under the anonymous types' member names, so the SQL is unchanged.

/// <summary>The run an eval import reads, as the import request captured it (<c>request.RunId</c>).</summary>
public sealed record ReviewEvalRunRequest(Guid RunId);

/// <summary>A finding of the run an eval case is imported from.</summary>
public sealed record ReviewEvalImportFindingRow
{
    public string FilePath { get; init; } = "";
    public int? LineStart { get; init; }
    public ReviewSeverity Severity { get; init; }
    public ReviewFindingStatus Status { get; init; }
    public List<string> Flags { get; init; } = [];
}

/// <summary>An eval run's first-iteration trigger (the eval label of a run made before the eval store).</summary>
public sealed record ReviewEvalTriggerRow
{
    public Guid RunId { get; init; }
    public string Trigger { get; init; } = "";
}

/// <summary>A dry run's stored template snapshot.</summary>
public sealed record ReviewEvalTemplateRunRow
{
    public Guid Id { get; init; }
    public string? TemplateSnapshotJson { get; init; }
}

/// <summary>A succeeded node execution's warnings.</summary>
public sealed record ReviewEvalWarningRow
{
    public Guid RunId { get; init; }
    public string[]? Warnings { get; init; }
}

/// <summary>What a run's cache hits saved.</summary>
public sealed record ReviewEvalSavedRow
{
    public Guid RunId { get; init; }
    public decimal Saved { get; init; }
}

/// <summary>A run's context packs' token estimate.</summary>
public sealed record ReviewEvalPackTokensRow
{
    public Guid RunId { get; init; }
    public long Tokens { get; init; }
}

/// <summary>
/// A run's prompt-cache reads and writes and its nodes' tokens. GitHub #173 follow-up: and its reviewer executions (agent nodes with an
/// item key) alone: how many, their tokens split into uncached input, cache write, cache read and output, and their cost.
/// </summary>
public sealed record ReviewEvalNodeTokensRow
{
    public Guid RunId { get; init; }
    public long CacheRead { get; init; }
    public long CacheWrite { get; init; }
    public long Total { get; init; }
    public int ReviewerCalls { get; init; }
    public long ReviewerUncached { get; init; }
    public long ReviewerCacheWrite { get; init; }
    public long ReviewerCacheRead { get; init; }
    public long ReviewerOutput { get; init; }
    public decimal ReviewerCost { get; init; }
}

/// <summary>
/// GitHub #152 follow-up: a run's model-call executions (not cache hits) that recorded a cost source, by source and the table that
/// priced them, with their count and cost.
/// </summary>
public sealed record ReviewEvalPricingRow
{
    /// <summary>GitHub #214: the source of an execution that cost something but recorded no cost source (an API call, say).</summary>
    public const string Unrecorded = "unrecorded";

    public Guid RunId { get; init; }
    public string Source { get; init; } = "";
    public string? Table { get; init; }
    public int Calls { get; init; }
    public decimal CostUsd { get; init; }
}

/// <summary>GitHub #214: a run's cost summed over all its node executions.</summary>
public sealed record ReviewEvalRunCostRow
{
    public Guid RunId { get; init; }
    public decimal CostUsd { get; init; }
}

/// <summary>
/// CARD-1729 Phase 9, round (d): what <c>ReviewEvalService</c> reads to import, export, score and compare evals (GitHub #94,
/// #118, #130, #136, #153, #156, #164, #165, #172, #173). Every read is untracked. Each method takes the run ids under the name
/// and type the service captured (<c>ids</c>, <c>runIds</c>, <c>runId</c>, <c>evidenceIds</c>, <c>prefix</c>, <c>request</c>,
/// <c>run</c>), so the SQL and its parameter names are unchanged.
/// </summary>
public interface IReviewEvalScoreStore
{
    /// <summary>The reviewer context reads (GitHub #172).</summary>
    IReviewContextReadStore ContextReads { get; }

    /// <summary>The model-call cache explanation reads (GitHub #136).</summary>
    IReviewModelCacheReadStore CacheReads { get; }

    /// <summary>The run an eval case is imported from, with its subject, or null.</summary>
    Task<ReviewRun?> ImportRunAsync(ReviewEvalRunRequest request, CancellationToken ct);

    /// <summary>The run's findings, as an import labels them.</summary>
    Task<List<ReviewEvalImportFindingRow>> ImportFindingsAsync(ReviewRun run, CancellationToken ct);

    /// <summary>The runs among <paramref name="ids"/> with their subjects and node executions, by id.</summary>
    Task<Dictionary<Guid, ReviewRun>> ArtifactRunsAsync(List<Guid> ids, CancellationToken ct);

    /// <summary>The first iterations whose trigger starts with <paramref name="prefix"/>.</summary>
    Task<List<ReviewEvalTriggerRow>> FirstIterationsAsync(string prefix, CancellationToken ct);

    /// <summary>The dry runs among <paramref name="runIds"/> with their template snapshots.</summary>
    Task<List<ReviewEvalTemplateRunRow>> TemplateRunsAsync(Guid[] runIds, CancellationToken ct);

    /// <summary>The warnings of the succeeded node executions of <paramref name="runIds"/> that have any.</summary>
    Task<List<ReviewEvalWarningRow>> SucceededWarningsAsync(Guid[] runIds, CancellationToken ct);

    /// <summary>The runs among <paramref name="runIds"/> with their subjects (GitHub #212: the head each reviewed), by id.</summary>
    Task<Dictionary<Guid, ReviewRun>> RunsAsync(List<Guid> runIds, CancellationToken ct);

    /// <summary>The findings of <paramref name="runIds"/>.</summary>
    Task<List<ReviewFinding>> FindingsAsync(List<Guid> runIds, CancellationToken ct);

    /// <summary>The succeeded decision executions of <paramref name="runIds"/> that recorded an output.</summary>
    Task<List<ReviewNodeExecution>> DecisionsAsync(List<Guid> runIds, CancellationToken ct);

    /// <summary>What each of <paramref name="runIds"/>' cache hits saved, by run (runs that saved nothing are absent).</summary>
    Task<Dictionary<Guid, decimal>> SavedAsync(List<Guid> runIds, CancellationToken ct);

    /// <summary>The top-level fan-out executions of <paramref name="runIds"/> that recorded an output.</summary>
    Task<List<ReviewNodeExecution>> FanOutsAsync(List<Guid> runIds, CancellationToken ct);

    /// <summary>GitHub #164: capped reviewer calls, and successful chain fallbacks that may carry a cap or a wall-time stop.</summary>
    Task<List<ReviewNodeExecution>> CappedAsync(List<Guid> runIds, CancellationToken ct);

    /// <summary>The run's succeeded top-level executions of <paramref name="evidenceIds"/> that recorded an output.</summary>
    Task<List<ReviewNodeExecution>> EvidenceAsync(Guid runId, List<string> evidenceIds, CancellationToken ct);

    /// <summary>Each run's context packs' token estimate, by run.</summary>
    Task<Dictionary<Guid, long>> PackTokensAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct);

    /// <summary>Each run's prompt-cache reads and writes and its nodes' tokens, by run.</summary>
    Task<Dictionary<Guid, ReviewEvalNodeTokensRow>> NodeTokensAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct);

    /// <summary>
    /// GitHub #152 follow-up: each run's priced executions by cost source and table (cache hits left out). GitHub #214: an execution
    /// that cost something without recording a source is a <see cref="ReviewEvalPricingRow.Unrecorded"/> row, so the rows sum
    /// to the run's cost.
    /// </summary>
    Task<List<ReviewEvalPricingRow>> PricingAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct);

    /// <summary>
    /// GitHub #214: each run's cost summed over all its node executions, the reviewer fan-out items included (as the run API and the
    /// cost footer count it), by run; runs with no executions are absent.
    /// </summary>
    Task<Dictionary<Guid, decimal>> RunCostsAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct);
}
