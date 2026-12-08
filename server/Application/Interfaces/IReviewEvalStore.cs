using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// GitHub #165: one case run of an eval, as the run's eval labels name it. GitHub #206: with the case file's text and hash as the eval
/// started (null for runs before it).
/// </summary>
public sealed record ReviewEvalRunRow(
    string EvalId,
    string Suite,
    string Case,
    string? Variant,
    int Repeat,
    Guid RunId,
    ReviewRunStatus Status,
    decimal CostUsd,
    DateTime StartedAt,
    DateTime UpdatedAt,
    string? CaseSnapshot = null,
    string? CaseHash = null);

/// <summary>
/// GitHub #165: named eval variants (a simple versioned row each), the runs of evals by their labels, and runs imported into
/// evals from elsewhere.
/// </summary>
public interface IReviewEvalStore
{
    /// <summary>Every variant, by name, untracked.</summary>
    Task<IReadOnlyList<ReviewEvalVariant>> ListVariantsAsync(CancellationToken ct);

    /// <summary>A variant by name (exact) or id; null when there is none.</summary>
    Task<ReviewEvalVariant?> FindVariantAsync(string nameOrId, CancellationToken ct);

    /// <summary>
    /// Creates the variant, or writes its next revision. With <paramref name="expectedRevision"/> set, a write over any other
    /// revision fails with <see cref="InvalidOperationException"/> (a lost update), so two editors never overwrite each other.
    /// </summary>
    Task<ReviewEvalVariant> SaveVariantAsync(string name, string? description, string definitionJson, string actor, DateTime now,
        int? expectedRevision, CancellationToken ct);

    /// <summary>Deletes the variant; false when there was none. Runs keep its name as their label.</summary>
    Task<bool> DeleteVariantAsync(string name, CancellationToken ct);

    /// <summary>Every case run of one eval, by case then repeat.</summary>
    Task<IReadOnlyList<ReviewEvalRunRow>> EvalRunsAsync(string evalId, CancellationToken ct);

    /// <summary>The case runs of the <paramref name="evals"/> most recently started evals, optionally of one suite or variant.</summary>
    Task<IReadOnlyList<ReviewEvalRunRow>> RecentEvalRunsAsync(string? suite, string? variant, int evals, CancellationToken ct);

    Task AddImportAsync(ReviewEvalImport import, CancellationToken ct);

    Task<ReviewEvalImport?> FindImportAsync(string evalId, CancellationToken ct);

    /// <summary>The <paramref name="limit"/> most recent imports, optionally of one suite or variant.</summary>
    Task<IReadOnlyList<ReviewEvalImport>> RecentImportsAsync(string? suite, string? variant, int limit, CancellationToken ct);
}
