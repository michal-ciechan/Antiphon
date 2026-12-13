using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>GitHub #239: <see cref="IAfterMergeStore"/> on the app database. Every row comes back detached.</summary>
public sealed class AfterMergeStore(AppDbContext db) : IAfterMergeStore
{
    private IQueryable<T> Read<T>() where T : class => db.Set<T>().AsNoTracking();

    public Task<List<DeployEnvironment>> EnvironmentsAsync(string? repo, CancellationToken ct) =>
        Read<DeployEnvironment>().Where(e => repo == null || e.Repo == repo).OrderBy(e => e.Repo).ThenBy(e => e.Order).ThenBy(e => e.Key).ToListAsync(ct);

    public Task<DeployEnvironment?> EnvironmentAsync(Guid id, CancellationToken ct) => Read<DeployEnvironment>().FirstOrDefaultAsync(e => e.Id == id, ct);

    public async Task<DeployEnvironment?> EnvironmentByNameAsync(ReviewHost host, string repo, string name, CancellationToken ct)
    {
        var lower = name.Trim().ToLowerInvariant();
        var candidates = await Read<DeployEnvironment>().Where(e => e.Host == host && e.Repo == repo).ToListAsync(ct);
        return candidates.FirstOrDefault(e => e.Key.ToLowerInvariant() == lower)
            ?? candidates.FirstOrDefault(e => e.GitHubEnvironment != null && e.GitHubEnvironment.ToLowerInvariant() == lower);
    }

    public Task<bool> SaveEnvironmentAsync(DeployEnvironment environment, bool isNew, CancellationToken ct) => SaveAsync(environment, isNew, e => e.Id, ct);

    public async Task<List<(ReviewHost Host, string Repo)>> TrackedReposAsync(DateTime since, CancellationToken ct)
    {
        var flows = await Read<ChangeFlow>().Where(f => f.Repo != "" && f.UpdatedAt >= since).Select(f => new { f.Host, f.Repo }).Distinct().ToListAsync(ct);
        var environments = await Read<DeployEnvironment>().Select(e => new { e.Host, e.Repo }).Distinct().ToListAsync(ct);
        return flows.Concat(environments).Select(x => (x.Host, x.Repo))
            .DistinctBy(x => (x.Host, x.Repo.ToLowerInvariant())).OrderBy(x => x.Repo).ToList();
    }

    public Task<Deployment?> DeploymentAsync(Guid id, CancellationToken ct) => Read<Deployment>().FirstOrDefaultAsync(d => d.Id == id, ct);

    public Task<Deployment?> DeploymentByExternalAsync(Guid environmentId, string externalId, CancellationToken ct) =>
        Read<Deployment>().FirstOrDefaultAsync(d => d.EnvironmentId == environmentId && d.ExternalId == externalId, ct);

    public Task<bool> SaveDeploymentAsync(Deployment deployment, bool isNew, CancellationToken ct) => SaveAsync(deployment, isNew, d => d.Id, ct);

    public Task<List<Deployment>> DeploymentsAsync(Guid environmentId, int take, CancellationToken ct) =>
        Read<Deployment>().Where(d => d.EnvironmentId == environmentId).OrderByDescending(d => d.CreatedAt).Take(take).ToListAsync(ct);

    public Task<List<Deployment>> DeploymentsForShaAsync(string repo, string sha, CancellationToken ct) =>
        Read<Deployment>().Where(d => d.Repo == repo && d.Sha == sha).OrderByDescending(d => d.CreatedAt).Take(50).ToListAsync(ct);

    public Task<Deployment?> LastGoodAsync(Guid environmentId, DateTime before, Guid except, CancellationToken ct) =>
        Read<Deployment>().Where(d => d.EnvironmentId == environmentId && d.Id != except && d.CreatedAt < before
                && (d.Status == Deployment.Succeeded || d.Status == Deployment.Inactive))
            .OrderByDescending(d => d.CreatedAt).FirstOrDefaultAsync(ct);

    public async Task<Deployment?> ClaimQueuedDeployAsync(DateTime now, CancellationToken ct)
    {
        var next = await Read<Deployment>().Where(d => d.Status == Deployment.Queued && d.Deployer == DeployEnvironment.DeployerAntiphon)
            .OrderBy(d => d.CreatedAt).Select(d => d.Id).FirstOrDefaultAsync(ct);
        if (next == Guid.Empty)
            return null;
        var claimed = await db.Set<Deployment>().Where(d => d.Id == next && d.Status == Deployment.Queued)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Deployment.Running).SetProperty(d => d.StartedAt, now), ct);
        return claimed == 1 ? await DeploymentAsync(next, ct) : null;
    }

    public Task<int> FailInterruptedDeploysAsync(DateTime before, DateTime now, CancellationToken ct) =>
        db.Set<Deployment>().Where(d => d.Status == Deployment.Running && d.Deployer == DeployEnvironment.DeployerAntiphon && d.StartedAt < before)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Deployment.Failed)
                .SetProperty(d => d.Note, "Interrupted (the server restarted mid-deploy).").SetProperty(d => d.FinishedAt, now), ct);

    public Task<Promotion?> PromotionAsync(Guid id, CancellationToken ct) => Read<Promotion>().FirstOrDefaultAsync(p => p.Id == id, ct);

    public Task<Promotion?> PromotionForAsync(Guid environmentId, string sha, CancellationToken ct) =>
        Read<Promotion>().FirstOrDefaultAsync(p => p.EnvironmentId == environmentId && p.Sha == sha, ct);

    public Task<bool> SavePromotionAsync(Promotion promotion, bool isNew, CancellationToken ct) => SaveAsync(promotion, isNew, p => p.Id, ct);

    public Task<List<Promotion>> PromotionsAsync(string? repo, IReadOnlyCollection<string> states, CancellationToken ct) =>
        Read<Promotion>().Where(p => (repo == null || p.Repo == repo) && (states.Count == 0 || states.Contains(p.State))).OrderByDescending(p => p.CreatedAt).Take(200).ToListAsync(ct);

    public Task<TestRun?> TestRunAsync(Guid id, CancellationToken ct) => Read<TestRun>().FirstOrDefaultAsync(t => t.Id == id, ct);

    public Task<TestRun?> TestRunByExternalAsync(string repo, string source, string externalId, CancellationToken ct) =>
        Read<TestRun>().FirstOrDefaultAsync(t => t.Repo == repo && t.Source == source && t.ExternalId == externalId, ct);

    public Task<bool> SaveTestRunAsync(TestRun run, bool isNew, CancellationToken ct) => SaveAsync(run, isNew, t => t.Id, ct);

    public Task<List<TestRun>> TestRunsForShaAsync(string repo, string sha, CancellationToken ct) =>
        Read<TestRun>().Where(t => t.Repo == repo && t.Sha == sha).OrderByDescending(t => t.CreatedAt).ToListAsync(ct);

    public Task<List<TestRun>> TestRunsAsync(Guid environmentId, int take, CancellationToken ct) =>
        Read<TestRun>().Where(t => t.EnvironmentId == environmentId).OrderByDescending(t => t.CreatedAt).Take(take).ToListAsync(ct);

    public Task<HealthWatch?> WatchAsync(Guid id, CancellationToken ct) => Read<HealthWatch>().FirstOrDefaultAsync(w => w.Id == id, ct);

    public Task<HealthWatch?> WatchForDeploymentAsync(Guid deploymentId, CancellationToken ct) =>
        Read<HealthWatch>().FirstOrDefaultAsync(w => w.DeploymentId == deploymentId, ct);

    public Task<bool> SaveWatchAsync(HealthWatch watch, bool isNew, CancellationToken ct) => SaveAsync(watch, isNew, w => w.Id, ct);

    public Task<List<HealthWatch>> WatchesAsync(IReadOnlyCollection<string> states, IReadOnlyCollection<string> rollbackStates, CancellationToken ct) =>
        Read<HealthWatch>().Where(w => states.Contains(w.State) || (w.RollbackState != null && rollbackStates.Contains(w.RollbackState)))
            .OrderBy(w => w.CreatedAt).Take(500).ToListAsync(ct);

    public Task<ShippedChange?> ShippedAsync(ReviewHost host, string repo, int prNumber, CancellationToken ct) =>
        Read<ShippedChange>().FirstOrDefaultAsync(s => s.Host == host && s.Repo == repo && s.PrNumber == prNumber, ct);

    public Task<bool> SaveShippedAsync(ShippedChange change, CancellationToken ct) => SaveAsync(change, true, s => s.Id, ct);

    public Task<List<ShippedChange>> ShippedSinceAsync(ReviewHost host, string repo, DateTime since, CancellationToken ct) =>
        Read<ShippedChange>().Where(s => s.Host == host && s.Repo == repo && s.CreatedAt >= since).OrderBy(s => s.MergedAt).ToListAsync(ct);

    public Task<List<ShippedChange>> ShippedByIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        Read<ShippedChange>().Where(s => ids.Contains(s.Id)).ToListAsync(ct);

    public async Task<List<MergedChangeCandidate>> MergedWithoutShippedAsync(DateTime since, int take, CancellationToken ct)
    {
        var shipped = Read<ShippedChange>();
        return await Read<ChangeFlow>()
            .Where(f => f.PrNumber != null && f.Repo != "" && f.PrState == "merged" && f.UpdatedAt >= since
                && !shipped.Any(s => s.Host == f.Host && s.Repo == f.Repo && s.PrNumber == f.PrNumber))
            .OrderBy(f => f.UpdatedAt).Take(take)
            .Select(f => new MergedChangeCandidate(f.Id, f.Host, f.Repo, f.PrNumber!.Value, f.Title, f.OwnerLogin, f.UpdatedAt))
            .ToListAsync(ct);
    }

    public Task<ChangeReach?> ReachAsync(Guid id, CancellationToken ct) => Read<ChangeReach>().FirstOrDefaultAsync(r => r.Id == id, ct);

    public Task<ChangeReach?> ReachForAsync(Guid shippedChangeId, Guid environmentId, CancellationToken ct) =>
        Read<ChangeReach>().FirstOrDefaultAsync(r => r.ShippedChangeId == shippedChangeId && r.EnvironmentId == environmentId, ct);

    public Task<bool> SaveReachAsync(ChangeReach reach, bool isNew, CancellationToken ct) => SaveAsync(reach, isNew, r => r.Id, ct);

    public Task<List<ChangeReach>> ReachesForChangeAsync(string repo, int prNumber, CancellationToken ct) =>
        Read<ChangeReach>().Where(r => r.Repo == repo && r.PrNumber == prNumber).ToListAsync(ct);

    public Task<List<ChangeReach>> ReachesForEnvironmentAsync(Guid environmentId, CancellationToken ct) =>
        Read<ChangeReach>().Where(r => r.EnvironmentId == environmentId).ToListAsync(ct);

    public Task<List<ChangeReach>> ReachesForDeploymentAsync(Guid deploymentId, CancellationToken ct) =>
        Read<ChangeReach>().Where(r => r.DeploymentId == deploymentId).OrderBy(r => r.PrNumber).ToListAsync(ct);

    public Task<List<ChangeReach>> UnseenReachesAsync(IReadOnlyCollection<string> states, DateTime since, CancellationToken ct) =>
        Read<ChangeReach>().Where(r => r.SeenAt == null && r.UpdatedAt >= since && states.Contains(r.State)).Take(500).ToListAsync(ct);

    private async Task<bool> SaveAsync<T>(T entity, bool isNew, Func<T, Guid> id, CancellationToken ct) where T : class
    {
        foreach (var stale in db.ChangeTracker.Entries<T>().Where(e => id(e.Entity) == id(entity) && !ReferenceEquals(e.Entity, entity)).ToList())
            stale.State = EntityState.Detached;
        if (isNew)
            db.Set<T>().Add(entity);
        else
            db.Set<T>().Update(entity);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException) when (isNew)
        {
            return false;
        }
        finally
        {
            db.Entry(entity).State = EntityState.Detached;
        }
    }
}
