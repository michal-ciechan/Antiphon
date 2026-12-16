using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #165: what a named eval variant changes for each case run, applied to that run alone. Every field is optional; an
/// absent one leaves the case, the start request or the instance as it is. A variant's field wins over the case's own pin
/// (workflow revision, CLI profile); the start request's explicit fields win over the variant's.
/// </summary>
public record ReviewEvalVariantDefinition
{
    /// <summary>An instance checks folder read in place of <c>Review:InstanceChecksPath</c> (the seeds, sources and repo checks still layer).</summary>
    public string? ChecksFolder { get; init; }

    /// <summary>Only these check ids are selectable (after layering); an id the catalogue lacks is reported on select.</summary>
    public List<string>? CheckIds { get; init; }

    /// <summary>A policy layer (GitHub #160) in the shape of <c>Review:Policy</c>, merged as the run's overrides.</summary>
    public JsonObject? PolicyOverrides { get; init; }

    /// <summary>A <c>Review:Decisions:Chains</c> chain every decision step uses (categorise, select, base drift, fix verify).</summary>
    public string? DecisionChain { get; init; }

    /// <summary>A <c>Review:Completions:Chains</c> chain every completion step uses (verify, prompt nodes).</summary>
    public string? CompletionChain { get; init; }

    /// <summary>Reviewer routing (GitHub #143, #153) over <c>Review:Reviewers</c>: category and path routes to a tier, chain or profile.</summary>
    public ReviewRunReviewerOverrides? Reviewers { get; init; }

    public Guid? WorkflowRevisionId { get; init; }

    /// <summary>GitHub #120: the CLI profile the reviewers use on the <c>cli</c> transport.</summary>
    public string? CliProfile { get; init; }

    /// <summary>GitHub #157: the credential profile the case runs' model calls use.</summary>
    public string? CredentialProfile { get; init; }

    /// <summary>GitHub #118: <c>use</c>, <c>refresh</c> or <c>bypass</c>.</summary>
    public string? ModelCache { get; init; }

    /// <summary>GitHub #172: the context plan's mode for the case runs: <c>off</c>, <c>rules</c> or <c>model</c>.</summary>
    public string? ContextPlanMode { get; init; }

    /// <summary>GitHub #275: the per-group prefetch's mode for the case runs: <c>off</c>, <c>rules</c> or <c>model</c>.</summary>
    public string? ContextPrefetchMode { get; init; }

    /// <summary>GitHub #275: each reviewer group's prefetch budget (tokens) for the case runs.</summary>
    public int? ContextPrefetchGroupTokens { get; init; }

    /// <summary>GitHub #275: the pull requests in which a group opened a file before it is prefetched for it by rule.</summary>
    public int? ContextPrefetchMinPullRequests { get; init; }

    /// <summary>GitHub #275: where prefetched files go: <c>auto</c>, <c>group</c> (each group's tail) or <c>shared</c> (the shared section).</summary>
    public string? ContextPrefetchPlacement { get; init; }

    /// <summary>GitHub #275 follow-up: what the rules count: <c>opened</c> (the default) or <c>used</c> (opened and cited, or opened in numbered PRs).</summary>
    public string? ContextPrefetchEvidence { get; init; }

    /// <summary>GitHub #275 follow-up: the most files prefetched for one group in the case runs.</summary>
    public int? ContextPrefetchMaxItemsPerGroup { get; init; }

    /// <summary>GitHub #275: the context plan's shared budget (tokens) for the case runs.</summary>
    public int? ContextPlanSharedTokens { get; init; }

    /// <summary>
    /// GitHub #173: the reviewer transport of every group of the case runs: <c>cli</c> (a CLI agent) or <c>api</c> (direct model API
    /// calls, <c>Review:Agents:Api</c>), or <c>delegation</c>; for a CLI-vs-API A/B, two variants that differ only here.
    /// </summary>
    public string? ReviewerTransport { get; init; }

    /// <summary>
    /// GitHub #173 follow-up: the <c>api</c> reviewers' tool loop for the case runs: <c>off</c> (single shot), <c>plan</c> (the tool loop
    /// when the context plan says the pack is insufficient) or <c>on</c> (every call), over <c>Review:Agents:Api:ToolLoop</c>; with
    /// <see cref="ReviewerTransport"/> the CLI, API single-shot and API tool-loop arms of the A/B.
    /// </summary>
    public string? ReviewerToolLoop { get; init; }

    /// <summary>
    /// GitHub #270: the reviewer session mode for the case runs: <c>per-group</c> (one CLI call per group) or <c>shared</c> (the groups as
    /// follow-up prompts in one resumed Claude Code session), over <c>Review:Reviewers:Session</c>; two variants that differ only here A/B it.
    /// </summary>
    public string? ReviewerSession { get; init; }

    /// <summary>
    /// GitHub #174 (point 8): candidate layer bundles: an org, team or facet layer read from another ref, sha, repo or folder for each
    /// case run, so a suite runs with the candidate layer against a variant (or none) with the current one.
    /// </summary>
    public List<Layers.ReviewBundleOverride>? Bundles { get; init; }

    /// <summary>
    /// GitHub #175: the team (<c>org/team</c>) whose bundle the case runs use, and facets to force (<c>facets</c>) or leave out
    /// (<c>excludeFacets</c>), over what Antiphon picks from the repo-to-team map and the diff.
    /// </summary>
    public Layers.ReviewLayerSelection? LayerSelection { get; init; }

    /// <summary>
    /// GitHub #192: candidate files written into the case runs' layers as if merged (repo, team or org; a path inside the bundle and its
    /// text): a learn proposal's A/B candidate runs its patch before the pull request merges.
    /// </summary>
    public List<Layers.ReviewLayerFileOverride>? Files { get; init; }

    /// <summary>The definition's own fields (no name or bookkeeping), for storage.</summary>
    public ReviewEvalVariantDefinition ToDefinition() => new()
    {
        ChecksFolder = Blank(ChecksFolder), CheckIds = CheckIds is { Count: > 0 } ids ? ids.Select(i => i.Trim()).ToList() : null,
        PolicyOverrides = PolicyOverrides is { Count: > 0 } ? PolicyOverrides.DeepClone().AsObject() : null,
        DecisionChain = Blank(DecisionChain), CompletionChain = Blank(CompletionChain),
        Reviewers = Reviewers is { IsEmpty: false } ? Reviewers : null,
        WorkflowRevisionId = WorkflowRevisionId is { } revision && revision != Guid.Empty ? revision : null,
        CliProfile = Blank(CliProfile), CredentialProfile = Blank(CredentialProfile), ModelCache = Blank(ModelCache),
        ContextPlanMode = Blank(ContextPlanMode), ReviewerTransport = Transport(ReviewerTransport), ReviewerToolLoop = ToolLoop(ReviewerToolLoop),
        ReviewerSession = Session(ReviewerSession),
        ContextPrefetchMode = Blank(ContextPrefetchMode), ContextPrefetchGroupTokens = ContextPrefetchGroupTokens,
        ContextPrefetchMinPullRequests = ContextPrefetchMinPullRequests, ContextPrefetchPlacement = Blank(ContextPrefetchPlacement),
        ContextPrefetchEvidence = Blank(ContextPrefetchEvidence), ContextPrefetchMaxItemsPerGroup = ContextPrefetchMaxItemsPerGroup,
        ContextPlanSharedTokens = ContextPlanSharedTokens,
        Bundles = Bundles is { Count: > 0 } bundles ? bundles.Where(b => !b.IsEmpty).ToList() : null,
        LayerSelection = LayerSelection?.Normalized(),
        Files = Files is { Count: > 0 } files ? files.ToList() : null,
    };

    /// <summary>The run overrides (check set, chains, reviewer routing) this variant gives each case run; null when it gives none.</summary>
    public ReviewRunOverrides? RunOverrides() => new ReviewRunOverrides
    {
        ChecksFolder = Blank(ChecksFolder), CheckIds = CheckIds is { Count: > 0 } ids ? ids : null,
        DecisionChain = Blank(DecisionChain), CompletionChain = Blank(CompletionChain), Reviewers = Reviewers,
        ContextPlanMode = Blank(ContextPlanMode), ReviewerTransport = Transport(ReviewerTransport), ReviewerToolLoop = ToolLoop(ReviewerToolLoop),
        ReviewerSession = Session(ReviewerSession),
        ContextPrefetchMode = Blank(ContextPrefetchMode), ContextPrefetchGroupTokens = ContextPrefetchGroupTokens,
        ContextPrefetchMinPullRequests = ContextPrefetchMinPullRequests, ContextPrefetchPlacement = Blank(ContextPrefetchPlacement),
        ContextPrefetchEvidence = Blank(ContextPrefetchEvidence), ContextPrefetchMaxItemsPerGroup = ContextPrefetchMaxItemsPerGroup,
        ContextPlanSharedTokens = ContextPlanSharedTokens,
        Bundles = Bundles is { Count: > 0 } bundles ? bundles.Where(b => !b.IsEmpty).ToList() : null,
        LayerSelection = LayerSelection?.Normalized(),
        Files = Files is { Count: > 0 } files ? files : null,
    } is { IsEmpty: false } overrides ? overrides : null;

    public static ReviewEvalVariantDefinition Read(string json) =>
        JsonSerializer.Deserialize<ReviewEvalVariantDefinition>(json, ReviewWalk.Json) ?? new ReviewEvalVariantDefinition();

    public string ToJson() => JsonSerializer.Serialize(ToDefinition(), ReviewWalk.Json);

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>GitHub #173: a known transport in its canonical spelling; an unknown one is kept as written, so validation names it.</summary>
    private static string? Transport(string? value) => ReviewAgentTransports.Normalize(value) ?? Blank(value);

    /// <summary>GitHub #173 follow-up: a known tool-loop mode in its canonical spelling; an unknown one is kept as written, so validation names it.</summary>
    private static string? ToolLoop(string? value) => ReviewApiToolLoops.Normalize(value) ?? Blank(value);

    /// <summary>GitHub #270: a known session mode in its canonical spelling; an unknown one is kept as written, so validation names it.</summary>
    private static string? Session(string? value) => string.IsNullOrWhiteSpace(value) ? null : ReviewReviewerSettings.ParseSession(value) ?? value.Trim();
}

/// <summary>GitHub #165: <c>POST /api/review-evals/variants</c> (create or replace by name) and <c>PUT .../variants/{name}</c>.</summary>
/// <remarks><see cref="ExpectedRevision"/>: the revision the editor read (0 for a new variant); a write over any other is a 409.</remarks>
public sealed record ReviewEvalVariantRequest : ReviewEvalVariantDefinition
{
    public string? Name { get; init; }

    public string? Description { get; init; }

    public int? ExpectedRevision { get; init; }
}

/// <summary>GitHub #165: a stored variant: its definition, name, revision and who last wrote it.</summary>
public sealed record ReviewEvalVariantDto : ReviewEvalVariantDefinition
{
    public required Guid Id { get; init; }

    public required string Name { get; init; }

    public string? Description { get; init; }

    public required int Revision { get; init; }

    public required string UpdatedBy { get; init; }

    public required DateTime CreatedAt { get; init; }

    public required DateTime UpdatedAt { get; init; }

    public static ReviewEvalVariantDto From(ReviewEvalVariant variant)
    {
        var d = ReviewEvalVariantDefinition.Read(variant.DefinitionJson);
        return new ReviewEvalVariantDto
        {
            Id = variant.Id, Name = variant.Name, Description = variant.Description, Revision = variant.Revision, UpdatedBy = variant.UpdatedBy,
            CreatedAt = variant.CreatedAt, UpdatedAt = variant.UpdatedAt,
            ChecksFolder = d.ChecksFolder, CheckIds = d.CheckIds, PolicyOverrides = d.PolicyOverrides, DecisionChain = d.DecisionChain,
            CompletionChain = d.CompletionChain, Reviewers = d.Reviewers, WorkflowRevisionId = d.WorkflowRevisionId, CliProfile = d.CliProfile,
            CredentialProfile = d.CredentialProfile, ModelCache = d.ModelCache, ContextPlanMode = d.ContextPlanMode,
            ReviewerTransport = d.ReviewerTransport, ReviewerToolLoop = d.ReviewerToolLoop, ReviewerSession = d.ReviewerSession,
            ContextPrefetchMode = d.ContextPrefetchMode, ContextPrefetchGroupTokens = d.ContextPrefetchGroupTokens,
            ContextPrefetchMinPullRequests = d.ContextPrefetchMinPullRequests, ContextPrefetchPlacement = d.ContextPrefetchPlacement,
            ContextPrefetchEvidence = d.ContextPrefetchEvidence, ContextPrefetchMaxItemsPerGroup = d.ContextPrefetchMaxItemsPerGroup,
            ContextPlanSharedTokens = d.ContextPlanSharedTokens, Bundles = d.Bundles, LayerSelection = d.LayerSelection, Files = d.Files,
        };
    }
}

/// <summary>
/// GitHub #165: one eval on the eval list: a local eval (its case runs) or an import. <see cref="Status"/> is <c>running</c> while a
/// case run is queued or running, <c>done</c> after, <c>imported</c> for an import; the headline is the scored eval's recall and
/// passed cases (null when its suite can no longer be read).
/// </summary>
public sealed record ReviewEvalSummaryDto(
    string EvalId,
    string Suite,
    string? Variant,
    bool Imported,
    string? Source,
    DateTime StartedAt,
    string Status,
    int Runs,
    int RunsDone,
    int Repeats,
    decimal CostUsd,
    int? Passed,
    int? Failed,
    double? Recall,
    int? Noise)
{
    /// <summary>
    /// GitHub #206: cases whose file changed (or was removed) since the eval ran; the headline is scored against the cases as it started.
    /// Null when the eval could not be scored.
    /// </summary>
    public int? CasesChanged { get; init; }
}

/// <summary>
/// GitHub #165: <c>POST /api/review-evals/imports</c>: a run made elsewhere, as the eval artifact bundle its engine exported
/// (<c>GET /api/review-evals/runs/{id}/artifacts</c>), labelled with a variant and where it came from.
/// </summary>
public sealed record ReviewEvalImportBundleRequest(ReviewEvalArtifactBundle? Bundle, string? Variant = null, string? Source = null);

public sealed record ReviewEvalImportedEval(string EvalId, string Suite, string? Variant, string? Source, int Cases, ReviewEvalScore Score);
