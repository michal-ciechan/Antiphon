using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>GitHub #239: a merged change flow that has no <see cref="ShippedChange"/> yet.</summary>
public sealed record MergedChangeCandidate(Guid FlowId, ReviewHost Host, string Repo, int PrNumber, string Title, string? Owner, DateTime UpdatedAt);

/// <summary>GitHub #239: environments, deployments, promotions, test runs, health watches, shipped changes and reaches.</summary>
public interface IAfterMergeStore
{
    Task<List<DeployEnvironment>> EnvironmentsAsync(string? repo, CancellationToken ct);
    Task<DeployEnvironment?> EnvironmentAsync(Guid id, CancellationToken ct);

    /// <summary>The repo's environment whose key or GitHub environment name is <paramref name="name"/> (case-insensitive).</summary>
    Task<DeployEnvironment?> EnvironmentByNameAsync(ReviewHost host, string repo, string name, CancellationToken ct);

    /// <summary>Adds or updates; false when an add lost a race on (host, repo, key).</summary>
    Task<bool> SaveEnvironmentAsync(DeployEnvironment environment, bool isNew, CancellationToken ct);

    /// <summary>Repos with a change flow updated since <paramref name="since"/>, or with an environment.</summary>
    Task<List<(ReviewHost Host, string Repo)>> TrackedReposAsync(DateTime since, CancellationToken ct);

    Task<Deployment?> DeploymentAsync(Guid id, CancellationToken ct);
    Task<Deployment?> DeploymentByExternalAsync(Guid environmentId, string externalId, CancellationToken ct);
    Task<bool> SaveDeploymentAsync(Deployment deployment, bool isNew, CancellationToken ct);

    /// <summary>The environment's deployments, newest first.</summary>
    Task<List<Deployment>> DeploymentsAsync(Guid environmentId, int take, CancellationToken ct);

    /// <summary>A repo's deployments of one SHA in any environment, newest first.</summary>
    Task<List<Deployment>> DeploymentsForShaAsync(string repo, string sha, CancellationToken ct);

    /// <summary>The newest deployment that succeeded here before <paramref name="before"/>, other than <paramref name="except"/>.</summary>
    Task<Deployment?> LastGoodAsync(Guid environmentId, DateTime before, Guid except, CancellationToken ct);

    /// <summary>Moves the oldest queued Antiphon-deployer deployment to running and returns it.</summary>
    Task<Deployment?> ClaimQueuedDeployAsync(DateTime now, CancellationToken ct);

    /// <summary>Running Antiphon deployments started before <paramref name="before"/> fail (the server restarted mid-deploy).</summary>
    Task<int> FailInterruptedDeploysAsync(DateTime before, DateTime now, CancellationToken ct);

    Task<Promotion?> PromotionAsync(Guid id, CancellationToken ct);
    Task<Promotion?> PromotionForAsync(Guid environmentId, string sha, CancellationToken ct);
    Task<bool> SavePromotionAsync(Promotion promotion, bool isNew, CancellationToken ct);
    Task<List<Promotion>> PromotionsAsync(string? repo, IReadOnlyCollection<string> states, CancellationToken ct);

    Task<TestRun?> TestRunAsync(Guid id, CancellationToken ct);
    Task<TestRun?> TestRunByExternalAsync(string repo, string source, string externalId, CancellationToken ct);
    Task<bool> SaveTestRunAsync(TestRun run, bool isNew, CancellationToken ct);
    Task<List<TestRun>> TestRunsForShaAsync(string repo, string sha, CancellationToken ct);

    /// <summary>The environment's test runs, newest first.</summary>
    Task<List<TestRun>> TestRunsAsync(Guid environmentId, int take, CancellationToken ct);

    Task<HealthWatch?> WatchAsync(Guid id, CancellationToken ct);
    Task<HealthWatch?> WatchForDeploymentAsync(Guid deploymentId, CancellationToken ct);
    Task<bool> SaveWatchAsync(HealthWatch watch, bool isNew, CancellationToken ct);

    /// <summary>Watches in <paramref name="states"/>, or with a rollback in <paramref name="rollbackStates"/>.</summary>
    Task<List<HealthWatch>> WatchesAsync(IReadOnlyCollection<string> states, IReadOnlyCollection<string> rollbackStates, CancellationToken ct);

    Task<ShippedChange?> ShippedAsync(ReviewHost host, string repo, int prNumber, CancellationToken ct);
    Task<bool> SaveShippedAsync(ShippedChange change, CancellationToken ct);
    Task<List<ShippedChange>> ShippedSinceAsync(ReviewHost host, string repo, DateTime since, CancellationToken ct);
    Task<List<ShippedChange>> ShippedByIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct);
    Task<List<MergedChangeCandidate>> MergedWithoutShippedAsync(DateTime since, int take, CancellationToken ct);

    Task<ChangeReach?> ReachAsync(Guid id, CancellationToken ct);
    Task<ChangeReach?> ReachForAsync(Guid shippedChangeId, Guid environmentId, CancellationToken ct);
    Task<bool> SaveReachAsync(ChangeReach reach, bool isNew, CancellationToken ct);
    Task<List<ChangeReach>> ReachesForChangeAsync(string repo, int prNumber, CancellationToken ct);
    Task<List<ChangeReach>> ReachesForEnvironmentAsync(Guid environmentId, CancellationToken ct);
    Task<List<ChangeReach>> ReachesForDeploymentAsync(Guid deploymentId, CancellationToken ct);

    /// <summary>Unseen reaches in <paramref name="states"/> since <paramref name="since"/>: what the notice items are made of.</summary>
    Task<List<ChangeReach>> UnseenReachesAsync(IReadOnlyCollection<string> states, DateTime since, CancellationToken ct);
}
