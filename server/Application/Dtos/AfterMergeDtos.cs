using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Dtos;

/// <summary>GitHub #239: a deployment of a SHA to an environment.</summary>
public sealed record DeploymentDto(
    Guid Id,
    Guid EnvironmentId,
    string Environment,
    string Repo,
    string Sha,
    string? Release,
    string Status,
    string Deployer,
    string Source,
    string? StartedBy,
    string? Url,
    string? LogUrl,
    string? Note,
    bool IsRollback,
    Guid? RollbackOfId,
    DateTime CreatedAt,
    DateTime? StartedAt,
    DateTime? FinishedAt,
    string? Log);

/// <summary>GitHub #239: a test run on a SHA, per environment or lane.</summary>
public sealed record TestRunDto(
    Guid Id,
    Guid? EnvironmentId,
    string Repo,
    string Name,
    string Sha,
    string? Release,
    string Status,
    int Passed,
    int Failed,
    int Skipped,
    string? Url,
    string Source,
    string? Summary,
    DateTime? StartedAt,
    DateTime? FinishedAt,
    DateTime CreatedAt);

/// <summary>GitHub #239: one check a promotion needs: <c>passed</c>, <c>failed</c>, <c>running</c> or <c>missing</c> on the SHA.</summary>
public sealed record PromotionCheckDto(string Name, string State, Guid? TestRunId, string? Url);

/// <summary>GitHub #239: the gate into an environment for one SHA.</summary>
public sealed record PromotionDto(
    Guid Id,
    Guid EnvironmentId,
    string Environment,
    Guid FromEnvironmentId,
    string FromEnvironment,
    string Repo,
    string Sha,
    string? Release,
    string State,
    IReadOnlyList<PromotionCheckDto> Checks,
    DateTime? SoakUntil,
    bool Soaked,
    bool Ready,
    string? NotReadyReason,
    IReadOnlyList<string> Approvers,
    string? DecidedBy,
    string? Note,
    DateTime CreatedAt,
    DateTime? DecidedAt,
    Guid? DeploymentId);

public sealed record HealthEvidenceDto(DateTime At, int? Status, string? Error);

/// <summary>GitHub #239: the watch after a deployment, and the rollback it proposed.</summary>
public sealed record HealthWatchDto(
    Guid Id,
    Guid DeploymentId,
    string Url,
    int ExpectStatus,
    string? ExpectText,
    DateTime Until,
    string State,
    int Probes,
    int Failures,
    int FailuresInRow,
    DateTime? LastAt,
    int? LastStatus,
    string? LastError,
    IReadOnlyList<HealthEvidenceDto> Evidence,
    Guid? PreviousDeploymentId,
    string? PreviousSha,
    string? PreviousRelease,
    string? RollbackState,
    string? RollbackBy,
    Guid? RollbackDeploymentId,
    DateTime? RegressedAt);

/// <summary>GitHub #239: an environment with what is in it now.</summary>
public sealed record EnvironmentDto(
    Guid Id,
    string Repo,
    string Key,
    string Label,
    string Kind,
    string? Deployer,
    string? Source,
    string? Url,
    string? Profile,
    IReadOnlyList<string> Checks,
    int SoakMinutes,
    bool Production,
    bool Declared,
    bool Gated,
    IReadOnlyList<string> Approvers,
    IReadOnlyList<string> PromoteChecks,
    bool ProposesRollback,
    string? HealthUrl,
    int Order,
    DeploymentDto? Current,
    DeploymentDto? Latest,
    TestRunDto? LatestTest,
    HealthWatchDto? Health,
    PromotionDto? Pending);

/// <summary>GitHub #239: <c>GET /api/environments</c>: one repo's environments in flow order (or every repo's).</summary>
public sealed record EnvironmentsViewDto(string? Repo, IReadOnlyList<string> Repos, IReadOnlyList<EnvironmentDto> Environments);

/// <summary>GitHub #239: <c>GET /api/environments/{id}</c>: an environment's history.</summary>
public sealed record EnvironmentHistoryDto(EnvironmentDto Environment, IReadOnlyList<DeploymentDto> Deployments, IReadOnlyList<TestRunDto> TestRuns,
    IReadOnlyList<PromotionDto> Promotions);

/// <summary>GitHub #239: a change a release shipped.</summary>
public sealed record ReleaseChangeDto(string Repo, int PrNumber, string Title, string? Author, string MergeSha, DateTime? MergedAt, string State,
    string Link, FlowStripDto? Strip, string? Url = null);

/// <summary>
/// GitHub #239: <c>GET /api/releases/{deploymentId}</c>: a deployment as a release: the changes it shipped (those that first reached the
/// environment with it), their strips, its checks and health, and what the release explainer deck needs (a member run, from and to refs).
/// </summary>
public sealed record ReleaseDto(
    DeploymentDto Deployment,
    EnvironmentDto Environment,
    DeploymentDto? Previous,
    IReadOnlyList<ReleaseChangeDto> Changes,
    IReadOnlyList<TestRunDto> TestRuns,
    HealthWatchDto? Health,
    PromotionDto? Promotion,
    Guid? DeckRunId,
    string? DeckFromRef,
    string DeckToRef);

/// <summary>
/// GitHub #239: <c>POST /api/deployments</c>: CI, a script or Antiphon's own deploy commands report a deployment. The same
/// <see cref="ExternalId"/> updates the same deployment (report <c>running</c>, then <c>succeeded</c>). An environment no flow
/// declares is created as undeclared.
/// </summary>
public sealed record ReportDeploymentRequest(
    string Repo,
    string Environment,
    string Sha,
    string Status,
    string? Release = null,
    string? ExternalId = null,
    string? StartedBy = null,
    string? Url = null,
    string? LogUrl = null,
    string? Note = null,
    ReviewHost? Host = null,
    DateTime? StartedAt = null,
    DateTime? FinishedAt = null);

/// <summary>
/// GitHub #239: <c>POST /api/test-runs</c>: CI, the nightly runner or an Antiphon lane posts a test run on a SHA. A run with no
/// <see cref="Environment"/> goes to the repo's lane whose profile or key is <see cref="Name"/>, if there is one.
/// </summary>
public sealed record ReportTestRunRequest(
    string Repo,
    string Name,
    string Sha,
    string Status,
    string? Environment = null,
    string? Release = null,
    int? Passed = null,
    int? Failed = null,
    int? Skipped = null,
    string? Url = null,
    string? Source = null,
    string? ExternalId = null,
    string? Summary = null,
    DateTime? StartedAt = null,
    DateTime? FinishedAt = null,
    ReviewHost? Host = null);

/// <summary>GitHub #239: <c>POST /api/promotions/{id}/decide</c>: <c>approve</c> or <c>reject</c>.</summary>
public sealed record DecidePromotionRequest(string Decision, string? Note = null);

/// <summary>GitHub #239: <c>GET /api/promotions/gate</c>: what a CI deploy job asks before deploying a SHA to a gated environment.</summary>
public sealed record PromotionGateDto(string Repo, string Environment, string Sha, bool Gated, bool Approved, string? State,
    IReadOnlyList<PromotionCheckDto> Checks, bool Soaked, string? DecidedBy);

/// <summary>GitHub #239: confirming or dismissing a proposed rollback.</summary>
public sealed record RollbackDecisionRequest(string? Note = null);

/// <summary>GitHub #239: the outcome of confirming a rollback.</summary>
public sealed record RollbackResultDto(Guid WatchId, string RollbackState, DeploymentDto Deployment, string Message);
