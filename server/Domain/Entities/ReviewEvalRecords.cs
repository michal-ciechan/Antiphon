using Antiphon.Server.Domain.Enums;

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

/// <summary>
/// GitHub #387: one run of a <c>replyIntent</c> eval case (a repeat of it). It has no review run: the row holds the case and the classifier's
/// settings as the eval started, and then what the classifier read and what its calls cost.
/// </summary>
public sealed class ReviewEvalReplyRun
{
    public Guid Id { get; set; }

    /// <summary>The eval it belongs to, with the review runs of the suite's other cases.</summary>
    public string EvalId { get; set; } = "";

    public string Suite { get; set; } = "";

    public string Case { get; set; } = "";

    public string? Variant { get; set; }

    public int Repeat { get; set; } = 1;

    /// <summary><c>Queued</c>, <c>Running</c>, <c>Closed</c> (done), <c>Failed</c> or <c>SkippedBudget</c>.</summary>
    public ReviewRunStatus Status { get; set; }

    /// <summary>The case file's text as the eval started, and its hash.</summary>
    public string CaseSnapshot { get; set; } = "";

    public string CaseHash { get; set; } = "";

    /// <summary>The <c>Review:Policy:ReplyIntent</c> it runs with (jsonb): the case's policy, the variant's or the held change's included.</summary>
    public string SettingsJson { get; set; } = "{}";

    public string? ModelCache { get; set; }

    public string? CredentialProfile { get; set; }

    /// <summary>What each reply was read as, and the calls (jsonb); null until it ran.</summary>
    public string? ResultJson { get; set; }

    public decimal CostUsd { get; set; }

    public decimal SavedUsd { get; set; }

    public string RequestedBy { get; set; } = "";

    public DateTime CreatedAt { get; set; }

    /// <summary>When it was last claimed; a run claimed long ago and not finished is run again.</summary>
    public DateTime? ClaimedAt { get; set; }

    public DateTime UpdatedAt { get; set; }
}
