using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Domain.Entities;

/// <summary>
/// GitHub #239 (team home phase 5, D8): one environment of a repo, read from the environment stages of its flows
/// (<c>.antiphon/flows/*.yaml</c> at the default branch). A stage is either a deploy target (<see cref="KindDeploy"/>: a URL, a
/// deployer, checks) or a test lane on a pinned SHA (<see cref="KindLane"/>, like Antiphon's own rc lane). An environment a
/// deployment names that no flow declares is kept with <see cref="Declared"/> false so its history still shows.
/// </summary>
public sealed class DeployEnvironment
{
    public const string KindDeploy = "deploy";
    public const string KindLane = "lane";

    /// <summary>CI deploys and Antiphon records it (GitHub Deployments, the webhook or the API) and gates promotion (D9).</summary>
    public const string DeployerCi = "ci";

    /// <summary>Antiphon runs the flow's deploy command on its runner and records the verdict (D9).</summary>
    public const string DeployerAntiphon = "antiphon";

    /// <summary>Where a CI environment's deployments come from: GitHub Deployments (polled and the webhook) or only the API.</summary>
    public const string SourceGitHub = "github";
    public const string SourceApi = "api";

    public Guid Id { get; set; }
    public ReviewHost Host { get; set; } = ReviewHost.GitHub;
    public string Repo { get; set; } = "";

    /// <summary>The flow stage id (<c>dev</c>, <c>beta</c>, <c>production</c>): unique per repo.</summary>
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public string Kind { get; set; } = KindDeploy;

    /// <summary><see cref="DeployerCi"/> or <see cref="DeployerAntiphon"/>; null for a lane.</summary>
    public string? Deployer { get; set; }

    /// <summary>For a CI environment, <see cref="SourceGitHub"/> or <see cref="SourceApi"/>.</summary>
    public string? Source { get; set; }

    /// <summary>The environment's name in GitHub Deployments when it differs from <see cref="Key"/>.</summary>
    public string? GitHubEnvironment { get; set; }

    public string? Url { get; set; }

    /// <summary>The deploy command an Antiphon deployer runs (in the project's checkout, with the SHA and release in the environment).</summary>
    public string? Command { get; set; }

    /// <summary>The command a confirmed rollback runs; without it the deploy command runs with the previous good release.</summary>
    public string? RollbackCommand { get; set; }

    /// <summary>A lane's test profile (<c>rc</c>).</summary>
    public string? Profile { get; set; }

    /// <summary>The checks (test run names) a deployment here is expected to pass, as a JSON array.</summary>
    public string ChecksJson { get; set; } = "[]";

    /// <summary>How long a release must sit here, passing, before it can be promoted onward.</summary>
    public int SoakMinutes { get; set; }

    /// <summary>The health watch after a deployment: URL, expected status and text, window (JSON, or null for none).</summary>
    public string? HealthJson { get; set; }

    /// <summary>The promotion gate INTO this environment: approvers, required checks, soak (JSON, or null when nothing gates it).</summary>
    public string? PromoteJson { get; set; }

    /// <summary><c>propose</c> (D10: a health regression raises a Rollback item) or null.</summary>
    public string? Rollback { get; set; }

    /// <summary>The production environment: "my change reached production" and regression pushes key on it.</summary>
    public bool Production { get; set; }

    public int Order { get; set; }
    public string? FlowName { get; set; }
    public bool Declared { get; set; } = true;
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>GitHub #239: a deployment of a SHA (or release) to an environment, by CI or by Antiphon.</summary>
public sealed class Deployment
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";

    /// <summary>A later deployment replaced it (GitHub's <c>inactive</c>).</summary>
    public const string Inactive = "inactive";

    /// <summary>A rollback asked of a CI environment with no rollback command: CI has to redeploy the named release.</summary>
    public const string Requested = "requested";

    public const string FromGitHub = "github";
    public const string FromWebhook = "webhook";
    public const string FromApi = "api";
    public const string FromAntiphon = "antiphon";

    public Guid Id { get; set; }
    public Guid EnvironmentId { get; set; }
    public ReviewHost Host { get; set; } = ReviewHost.GitHub;
    public string Repo { get; set; } = "";
    public string Sha { get; set; } = "";
    public string? Release { get; set; }
    public string Status { get; set; } = Queued;
    public string Deployer { get; set; } = DeployEnvironment.DeployerCi;
    public string Source { get; set; } = FromApi;

    /// <summary>The reporter's id (GitHub deployment id, a CI run id): the same id updates the same row.</summary>
    public string? ExternalId { get; set; }
    public string? StartedBy { get; set; }
    public string? Url { get; set; }
    public string? LogUrl { get; set; }
    public string? Note { get; set; }
    public bool IsRollback { get; set; }
    public Guid? RollbackOfId { get; set; }
    public Guid? PromotionId { get; set; }
    public Guid? HealthWatchId { get; set; }

    /// <summary>The last lines an Antiphon deployer's command printed.</summary>
    public string? Log { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
}

/// <summary>
/// GitHub #239: the gate before a release enters an environment that has a <c>promote</c> block: its approvers, the checks the
/// release must have passed, and the soak it must have sat in the environment before. A Needs me item for the approvers (D4).
/// </summary>
public sealed class Promotion
{
    public const string Waiting = "waiting";
    public const string Approved = "approved";
    public const string Rejected = "rejected";
    public const string Deploying = "deploying";
    public const string Done = "done";
    public const string Failed = "failed";

    /// <summary>A newer release reached the source environment first; this one will not be promoted.</summary>
    public const string Superseded = "superseded";

    public Guid Id { get; set; }
    public Guid EnvironmentId { get; set; }
    public Guid FromEnvironmentId { get; set; }
    public ReviewHost Host { get; set; } = ReviewHost.GitHub;
    public string Repo { get; set; } = "";
    public string Sha { get; set; } = "";
    public string? Release { get; set; }
    public string State { get; set; } = Waiting;

    /// <summary>The check names the release must have passed, as a JSON array.</summary>
    public string ChecksJson { get; set; } = "[]";

    /// <summary>The release has soaked in the source environment once this passes.</summary>
    public DateTime? SoakUntil { get; set; }
    public string? DecidedBy { get; set; }
    public string? Note { get; set; }
    public Guid? DeploymentId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? DecidedAt { get; set; }
}

/// <summary>GitHub #239: one test run on a SHA, per environment or lane: posted by CI, the nightly runner, or an Antiphon lane.</summary>
public sealed class TestRun
{
    public const string Running = "running";
    public const string Passed = "passed";
    public const string Failed = "failed";

    public Guid Id { get; set; }
    public ReviewHost Host { get; set; } = ReviewHost.GitHub;
    public string Repo { get; set; } = "";
    public Guid? EnvironmentId { get; set; }

    /// <summary>The check's name (<c>smoke</c>, <c>e2e</c>, <c>rc</c>): promotion gates name checks by it.</summary>
    public string Name { get; set; } = "";
    public string Sha { get; set; } = "";
    public string? Release { get; set; }
    public string Status { get; set; } = Running;
    public int PassedCount { get; set; }
    public int FailedCount { get; set; }
    public int SkippedCount { get; set; }
    public string? Url { get; set; }
    public string Source { get; set; } = "";
    public string? ExternalId { get; set; }
    public string? Summary { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// GitHub #239 (D10): the watch after a deployment: the URL is probed every minute for the window; enough failures in a row is a
/// regression, which proposes a rollback to the previous good release. Antiphon never rolls back by itself.
/// </summary>
public sealed class HealthWatch
{
    public const string Watching = "watching";
    public const string Healthy = "healthy";
    public const string Regressed = "regressed";
    public const string Stopped = "stopped";

    public const string RollbackProposed = "proposed";
    public const string RollbackRunning = "running";
    public const string RollbackDone = "done";
    public const string RollbackFailed = "failed";
    public const string RollbackDismissed = "dismissed";

    public Guid Id { get; set; }
    public Guid DeploymentId { get; set; }
    public Guid EnvironmentId { get; set; }
    public ReviewHost Host { get; set; } = ReviewHost.GitHub;
    public string Repo { get; set; } = "";
    public string Url { get; set; } = "";
    public int ExpectStatus { get; set; } = 200;
    public string? ExpectText { get; set; }
    public DateTime Until { get; set; }
    public string State { get; set; } = Watching;
    public int Probes { get; set; }
    public int Failures { get; set; }
    public int FailuresInRow { get; set; }
    public DateTime? LastAt { get; set; }
    public int? LastStatus { get; set; }
    public string? LastError { get; set; }

    /// <summary>The failed probes that made the regression (time, status, error), as a JSON array.</summary>
    public string EvidenceJson { get; set; } = "[]";

    /// <summary>The last good deployment before this one: what a rollback deploys.</summary>
    public Guid? PreviousDeploymentId { get; set; }
    public string? RollbackState { get; set; }
    public string? RollbackBy { get; set; }
    public Guid? RollbackDeploymentId { get; set; }
    public DateTime? RegressedAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>GitHub #239: a merged pull request and its merge commit, the unit environments are reached by.</summary>
public sealed class ShippedChange
{
    public Guid Id { get; set; }
    public ReviewHost Host { get; set; } = ReviewHost.GitHub;
    public string Repo { get; set; } = "";
    public int PrNumber { get; set; }
    public string Title { get; set; } = "";
    public string? Author { get; set; }
    public string MergeSha { get; set; } = "";
    public DateTime? MergedAt { get; set; }
    public Guid? ChangeFlowId { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// GitHub #239: how far a shipped change got in one environment: the deployment or test run whose SHA contains its merge commit.
/// Drives the change's strip, "my change reached production" and "a check failed on my change" (D13).
/// </summary>
public sealed class ChangeReach
{
    public const string Deploying = "deploying";
    public const string Deployed = "deployed";
    public const string Passed = "passed";
    public const string Failed = "failed";
    public const string RolledBack = "rolled-back";

    public Guid Id { get; set; }
    public Guid ShippedChangeId { get; set; }
    public Guid EnvironmentId { get; set; }
    public ReviewHost Host { get; set; } = ReviewHost.GitHub;
    public string Repo { get; set; } = "";
    public int PrNumber { get; set; }
    public string Sha { get; set; } = "";
    public Guid? DeploymentId { get; set; }
    public Guid? TestRunId { get; set; }
    public string State { get; set; } = Deployed;
    public string? Detail { get; set; }

    /// <summary>When the author dismissed the "reached production" or "check failed" item.</summary>
    public DateTime? SeenAt { get; set; }
    public DateTime At { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
