using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>
/// GitHub #239: the after-merge tables (Environments, Deployments, Promotions, TestRuns, HealthWatches, ShippedChanges,
/// ChangeReaches) are applied, and <see cref="AfterMergeStore"/> keeps one environment per key, one deployment per external id, one
/// promotion per SHA, one shipped change per PR and one reach per change and environment; finds environments by GitHub name; claims a
/// queued Antiphon deploy once; fails deploys a restart cut off; finds the last good deployment; lists merged flows with no shipped
/// change and unseen reaches. <c>Down</c> is read, not run.
/// </summary>
[Category("Integration")]
public sealed class AfterMergeSchemaTests
{
    private static readonly DateTime Now = DateTime.Parse("2026-12-13T10:00:00Z").ToUniversalTime();

    [Test]
    public async Task After_merge_schema_round_trips_environments_deployments_promotions_runs_watches_and_reaches()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain(id => id.EndsWith("_TeamHomeAfterMerge", StringComparison.Ordinal));

        var columns = await db.Database.SqlQueryRaw<string>("""
            SELECT table_name || ':' || column_name || ':' || udt_name || ':' || is_nullable AS "Value"
            FROM information_schema.columns
            WHERE table_schema = current_schema()
              AND table_name IN ('Environments', 'Deployments', 'Promotions', 'TestRuns', 'HealthWatches', 'ShippedChanges', 'ChangeReaches')
            """).ToListAsync();
        columns.ShouldContain("Environments:Key:varchar:NO");
        columns.ShouldContain("Environments:PromoteJson:varchar:YES");
        columns.ShouldContain("Deployments:ExternalId:varchar:YES");
        columns.ShouldContain("Deployments:IsRollback:bool:NO");
        columns.ShouldContain("Promotions:SoakUntil:timestamptz:YES");
        columns.ShouldContain("TestRuns:PassedCount:int4:NO");
        columns.ShouldContain("HealthWatches:EvidenceJson:varchar:NO");
        columns.ShouldContain("ShippedChanges:MergeSha:varchar:NO");
        columns.ShouldContain("ChangeReaches:SeenAt:timestamptz:YES");

        var store = new AfterMergeStore(db);

        // Environments: one per key; found by key or by GitHub environment name, case-insensitively.
        var dev = Env("dev", 0, github: "Development");
        var prod = Env("production", 1);
        (await store.SaveEnvironmentAsync(dev, true, default)).ShouldBeTrue();
        (await store.SaveEnvironmentAsync(prod, true, default)).ShouldBeTrue();
        (await store.SaveEnvironmentAsync(Env("dev", 5), true, default)).ShouldBeFalse("the key is taken");
        (await store.EnvironmentByNameAsync(ReviewHost.GitHub, "acme/widgets", "development", default))!.Id.ShouldBe(dev.Id);
        (await store.EnvironmentByNameAsync(ReviewHost.GitHub, "acme/widgets", "PRODUCTION", default))!.Id.ShouldBe(prod.Id);
        (await store.EnvironmentsAsync("acme/widgets", default)).Select(e => e.Key).ShouldBe(["dev", "production"]);

        // Deployments: one per external id; the last good one skips failures; a queued Antiphon deploy is claimed once.
        var good = Deploy(prod, "aaa1111", Deployment.Succeeded, Now.AddHours(-3), "github:1");
        var bad = Deploy(prod, "bbb2222", Deployment.Failed, Now.AddHours(-2), "github:2");
        var latest = Deploy(prod, "ccc3333", Deployment.Succeeded, Now.AddHours(-1), "github:3");
        foreach (var d in new[] { good, bad, latest })
            (await store.SaveDeploymentAsync(d, true, default)).ShouldBeTrue();
        (await store.SaveDeploymentAsync(Deploy(prod, "ddd4444", Deployment.Queued, Now, "github:3"), true, default)).ShouldBeFalse();
        (await store.DeploymentByExternalAsync(prod.Id, "github:2", default))!.Id.ShouldBe(bad.Id);
        (await store.LastGoodAsync(prod.Id, latest.CreatedAt, latest.Id, default))!.Id.ShouldBe(good.Id);
        (await store.DeploymentsForShaAsync("acme/widgets", "ccc3333", default)).ShouldHaveSingleItem().Id.ShouldBe(latest.Id);
        var queued = Deploy(prod, "eee5555", Deployment.Queued, Now, null);
        queued.Deployer = DeployEnvironment.DeployerAntiphon;
        await store.SaveDeploymentAsync(queued, true, default);
        var claimed = (await store.ClaimQueuedDeployAsync(Now, default))!;
        (claimed.Id, claimed.Status, claimed.StartedAt).ShouldBe((queued.Id, Deployment.Running, (DateTime?)Now));
        (await store.ClaimQueuedDeployAsync(Now, default)).ShouldBeNull();
        (await store.FailInterruptedDeploysAsync(Now.AddMinutes(1), Now.AddMinutes(2), default)).ShouldBe(1);
        (await store.DeploymentAsync(queued.Id, default))!.Status.ShouldBe(Deployment.Failed);

        // Promotions: one per environment and SHA; no states means all.
        var promotion = new Promotion
        {
            Id = Guid.NewGuid(), EnvironmentId = prod.Id, FromEnvironmentId = dev.Id, Repo = "acme/widgets", Sha = "fff6666", State = Promotion.Waiting,
            ChecksJson = "[\"e2e\"]", SoakUntil = Now.AddHours(1), CreatedAt = Now,
        };
        (await store.SavePromotionAsync(promotion, true, default)).ShouldBeTrue();
        (await store.SavePromotionAsync(new Promotion
        {
            Id = Guid.NewGuid(), EnvironmentId = prod.Id, FromEnvironmentId = dev.Id, Repo = "acme/widgets", Sha = "fff6666", State = Promotion.Waiting,
            CreatedAt = Now,
        }, true, default)).ShouldBeFalse();
        (await store.PromotionsAsync("acme/widgets", [Promotion.Waiting], default)).ShouldHaveSingleItem();
        (await store.PromotionsAsync(null, [], default)).ShouldHaveSingleItem();
        (await store.PromotionsAsync(null, [Promotion.Done], default)).ShouldBeEmpty();

        // Test runs: by external id per source; per SHA.
        var run = new TestRun
        {
            Id = Guid.NewGuid(), Repo = "acme/widgets", EnvironmentId = dev.Id, Name = "e2e", Sha = "fff6666", Status = TestRun.Passed, PassedCount = 12,
            Source = "nightly", ExternalId = "run-1", CreatedAt = Now,
        };
        (await store.SaveTestRunAsync(run, true, default)).ShouldBeTrue();
        (await store.TestRunByExternalAsync("acme/widgets", "nightly", "run-1", default))!.PassedCount.ShouldBe(12);
        (await store.TestRunsForShaAsync("acme/widgets", "fff6666", default)).ShouldHaveSingleItem();
        (await store.TestRunsAsync(dev.Id, 5, default)).ShouldHaveSingleItem();

        // Health watches: one per deployment; listed by state or rollback state.
        var watch = new HealthWatch
        {
            Id = Guid.NewGuid(), DeploymentId = latest.Id, EnvironmentId = prod.Id, Repo = "acme/widgets", Url = "https://example.test/health",
            Until = Now.AddHours(1), State = HealthWatch.Regressed, RollbackState = HealthWatch.RollbackProposed, PreviousDeploymentId = good.Id,
            CreatedAt = Now, UpdatedAt = Now,
        };
        (await store.SaveWatchAsync(watch, true, default)).ShouldBeTrue();
        (await store.WatchForDeploymentAsync(latest.Id, default))!.Id.ShouldBe(watch.Id);
        (await store.WatchesAsync([], [HealthWatch.RollbackProposed], default)).ShouldHaveSingleItem();
        (await store.WatchesAsync([HealthWatch.Watching], [], default)).ShouldBeEmpty();

        // Shipped changes: merged flows without one are candidates; one per PR.
        db.Set<ChangeFlow>().AddRange(Flow(7, "merged"), Flow(8, "open"));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var candidate = (await store.MergedWithoutShippedAsync(Now.AddDays(-1), 10, default)).ShouldHaveSingleItem();
        (candidate.Repo, candidate.PrNumber, candidate.Owner).ShouldBe(("acme/widgets", 7, "carol"));
        var shipped = new ShippedChange
        {
            Id = Guid.NewGuid(), Repo = "acme/widgets", PrNumber = 7, Title = "change 7", Author = "carol", MergeSha = "ccc3333", MergedAt = Now.AddHours(-2),
            CreatedAt = Now,
        };
        (await store.SaveShippedAsync(shipped, default)).ShouldBeTrue();
        (await store.SaveShippedAsync(new ShippedChange { Id = Guid.NewGuid(), Repo = "acme/widgets", PrNumber = 7, Title = "again", MergeSha = "x",
            CreatedAt = Now }, default)).ShouldBeFalse();
        (await store.MergedWithoutShippedAsync(Now.AddDays(-1), 10, default)).ShouldBeEmpty();
        (await store.ShippedSinceAsync(ReviewHost.GitHub, "acme/widgets", Now.AddDays(-1), default)).ShouldHaveSingleItem();

        // Reaches: one per change and environment; unseen ones by state.
        var reach = new ChangeReach
        {
            Id = Guid.NewGuid(), ShippedChangeId = shipped.Id, EnvironmentId = prod.Id, Repo = "acme/widgets", PrNumber = 7, Sha = "ccc3333",
            DeploymentId = latest.Id, State = ChangeReach.Deployed, At = Now, CreatedAt = Now, UpdatedAt = Now,
        };
        (await store.SaveReachAsync(reach, true, default)).ShouldBeTrue();
        (await store.SaveReachAsync(new ChangeReach { Id = Guid.NewGuid(), ShippedChangeId = shipped.Id, EnvironmentId = prod.Id, Repo = "acme/widgets",
            PrNumber = 7, Sha = "x", State = ChangeReach.Deploying, CreatedAt = Now, UpdatedAt = Now }, true, default)).ShouldBeFalse();
        (await store.ReachesForChangeAsync("acme/widgets", 7, default)).ShouldHaveSingleItem();
        (await store.ReachesForDeploymentAsync(latest.Id, default)).ShouldHaveSingleItem();
        (await store.UnseenReachesAsync([ChangeReach.Deployed], Now.AddDays(-1), default)).ShouldHaveSingleItem();
        reach.SeenAt = Now;
        await store.SaveReachAsync(reach, false, default);
        (await store.UnseenReachesAsync([ChangeReach.Deployed], Now.AddDays(-1), default)).ShouldBeEmpty();
        db.ChangeTracker.Entries<ChangeReach>().ShouldBeEmpty();

        var assembly = db.GetService<IMigrationsAssembly>();
        var id = assembly.Migrations.Keys.Single(key => key.EndsWith("_TeamHomeAfterMerge", StringComparison.Ordinal));
        var down = assembly.CreateMigration(assembly.Migrations[id], db.Database.ProviderName!).DownOperations;
        down.OfType<DropTableOperation>().Select(o => o.Name).Order().ShouldBe(
            ["ChangeReaches", "Deployments", "Environments", "HealthWatches", "Promotions", "ShippedChanges", "TestRuns"]);
    }

    private static DeployEnvironment Env(string key, int order, string? github = null) => new()
    {
        Id = Guid.NewGuid(), Repo = "acme/widgets", Key = key, Label = key, Kind = DeployEnvironment.KindDeploy, Deployer = DeployEnvironment.DeployerCi,
        Source = DeployEnvironment.SourceGitHub, GitHubEnvironment = github, Order = order, CreatedAt = Now, UpdatedAt = Now,
    };

    private static Deployment Deploy(DeployEnvironment env, string sha, string status, DateTime at, string? external) => new()
    {
        Id = Guid.NewGuid(), EnvironmentId = env.Id, Repo = env.Repo, Sha = sha, Status = status, Deployer = DeployEnvironment.DeployerCi,
        Source = Deployment.FromGitHub, ExternalId = external, CreatedAt = at,
    };

    private static ChangeFlow Flow(int pr, string state) => new()
    {
        Id = Guid.NewGuid(), Repo = "acme/widgets", PrNumber = pr, Title = $"change {pr}", FlowName = "feature", Layer = "repo",
        Location = ".antiphon/flows/feature.yaml", Revision = "abc123def456", DefinitionJson = "{}", Source = "rules", Reason = "hints",
        PrState = state, OwnerLogin = "carol", CreatedAt = Now, UpdatedAt = Now,
    };
}
