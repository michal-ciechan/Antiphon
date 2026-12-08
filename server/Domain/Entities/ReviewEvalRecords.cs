namespace Antiphon.Server.Domain.Entities;

/// <summary>
/// GitHub #165: a named eval variant: what one arm of an A/B eval changes for every case run (a check set, policy overrides,
/// decision and completion chains, reviewer routing, a workflow revision, a CLI profile, a credential profile, the model-cache
/// directive). <see cref="DefinitionJson"/> holds those fields (jsonb); every write bumps <see cref="Revision"/>, and a run
/// records what it applied (its own columns, policy stamp and run overrides), so a later edit never changes a past run.
/// </summary>
public sealed class ReviewEvalVariant
{
    public Guid Id { get; set; }

    /// <summary>A short slug, unique; the label runs carry.</summary>
    public string Name { get; set; } = "";

    public string? Description { get; set; }

    /// <summary>The variant's fields (jsonb, camelCase).</summary>
    public string DefinitionJson { get; set; } = "{}";

    public int Revision { get; set; }

    public string UpdatedBy { get; set; } = "";

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// GitHub #165: a run made elsewhere (another engine version or instance), imported into an eval so it is scored and compared
/// beside local evals. <see cref="BundleJson"/> is the eval artifact bundle (<c>GET /api/review-evals/runs/{id}/artifacts</c>):
/// each case's findings, categories, selected checks and cost.
/// </summary>
public sealed class ReviewEvalImport
{
    public Guid Id { get; set; }

    /// <summary>The eval id the import is listed and compared under (12 characters, like a local eval's).</summary>
    public string EvalId { get; set; } = "";

    public string Suite { get; set; } = "";

    public string? Variant { get; set; }

    /// <summary>Where the run came from (free text: an engine version, an instance name), shown on the eval list.</summary>
    public string? Source { get; set; }

    /// <summary>The imported eval's own id on the engine that made it, when it had one.</summary>
    public string? SourceEvalId { get; set; }

    public string BundleJson { get; set; } = "{}";

    /// <summary>
    /// GitHub #206: the suite's case files the import was graded against, by case (jsonb: <c>{ "case": { "hash", "text" } }</c>), so a
    /// later edit to a case does not change the import's score; null for imports before GitHub #206 (they score the current files).
    /// </summary>
    public string? CaseSnapshotsJson { get; set; }

    public int Cases { get; set; }

    public decimal CostUsd { get; set; }

    public string ImportedBy { get; set; } = "";

    public DateTime ImportedAt { get; set; }
}
