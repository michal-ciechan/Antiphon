using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Options;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>CARD-0505 V-4. The migration adds empty tables and the seed is written by initialization.</summary>
[Category("Integration")]
public sealed class DispatchConcurrencyMigrationTests
{
    [Test]
    public async Task Empty_tip_enforces_unique_settings_and_initializes_from_config()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var now = DispatchConcurrencyTestHost.SeedInstant.UtcDateTime;
        await ExpectUniqueAsync(schema.ConnectionString, db =>
        {
            db.DispatchConcurrencySettings.Add(Settings("global", now));
            db.DispatchConcurrencySettings.Add(Settings("global", now));
        }, "IX_DispatchConcurrencySettings_ScopeKey");
        await ExpectUniqueAsync(schema.ConnectionString, db =>
        {
            var row = Settings("probe", now);
            db.DispatchConcurrencySettings.Add(row);
            db.DispatchConcurrencyRevisions.Add(Revision(row.Id, now));
            db.DispatchConcurrencyRevisions.Add(Revision(row.Id, now));
        }, "IX_DispatchConcurrencyRevisions_SettingsId_Revision");

        await using (var db = NewDb(schema.ConnectionString))
        {
            (await db.DispatchConcurrencySettings.CountAsync()).ShouldBe(0, "bound-seed");
            (await db.DispatchConcurrencyRevisions.CountAsync()).ShouldBe(0, "bound-seed");
            var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DispatchConcurrencyTestHost.SeedInstant);
            var read = await new DispatchConcurrencySettingsService(
                new DispatchConcurrencySettingsStore(db), new EfUnitOfWork(db), new EfAdvisoryLocks(db), Options.Create(DispatchConcurrencyTestHost.BoundSettings()), clock, new MockEventBus())
                .GetGlobalAsync(CancellationToken.None);
            read.Seed.MaxParallel.ShouldBe(9, "bound-seed");
            read.Seed.Roles.Single(role => role.Role == "Code").MaxParallel.ShouldBe(5, "bound-seed");
            read.Provenance.ShouldBe("Migration", "bound-seed");
            read.Reason.ShouldBe(DispatchConcurrencySettingsService.MigrationReason, "bound-seed");
            (await db.DispatchConcurrencySettings.CountAsync()).ShouldBe(1, "bound-seed");
            (await db.DispatchConcurrencyRevisions.CountAsync()).ShouldBe(1, "bound-seed");
        }
    }

    [Test]
    public async Task Initialize_from_nondefault_config_then_restart()
    {
        await using var shop = await DispatchConcurrencyShop.Open();

        var imported = await shop.ReadGlobalAsync();
        imported.Seed.MaxParallel.ShouldBe(9, "restart-durable");
        imported.Seed.Roles.Single(role => role.Role == "Code").MaxParallel.ShouldBe(5, "restart-durable");
        imported.Revision.ShouldBe(1, "restart-durable");

        var updated = await shop.PutGlobalAsync(1, """{"mode":"SeparateQueues","maxParallel":8}""", "separate");
        updated.Revision.ShouldBe(2, "restart-durable");
        updated.Effective.Mode.ShouldBe("SeparateQueues", "restart-durable");
        var project = await shop.PutProjectAsync(
            shop.ProjectP, 0, 2, """{"maxQueued":1,"roles":{"Code":{"maxParallel":2}}}""", "project");
        project.Revision.ShouldBe(1, "restart-durable");

        var divergent = new DelegationSettings { MaxOpenTasks = 2 };
        divergent.RolePolicy["Code"].RecommendedInFlight = 1;
        await using (var db = shop.Db())
        {
            var service = shop.Service(db, divergent);
            var again = await service.GetGlobalAsync(CancellationToken.None);
            again.Revision.ShouldBe(2, "restart-durable");
            again.Seed.MaxParallel.ShouldBe(9, "restart-durable");
            again.Seed.Roles.Single(role => role.Role == "Code").MaxParallel.ShouldBe(5, "restart-durable");
            again.Effective.Mode.ShouldBe("SeparateQueues", "restart-durable");
            again.Effective.MaxParallel.ShouldBe(8, "restart-durable");
            var still = await service.GetProjectAsync(shop.ProjectP, CancellationToken.None);
            still.Revision.ShouldBe(1, "restart-durable");
            still.GlobalRevision.ShouldBe(2, "restart-durable");
            still.Effective.MaxQueued.ShouldBe(1, "restart-durable");
            still.Effective.Roles.Single(role => role.Role == "Code").MaxParallel.ShouldBe(2, "restart-durable");
            still.Effective.Roles.Single(role => role.Role == "Code").MaxParallelSource.ShouldBe("project", "restart-durable");
        }

        var clearedProject = await shop.PutProjectAsync(shop.ProjectP, 1, 2, "{}", "clear project");
        clearedProject.Revision.ShouldBe(2, "clear-inherits");
        var cleared = await shop.PutGlobalAsync(2, "{}", "clear global");
        cleared.Revision.ShouldBe(3, "clear-inherits");
        cleared.Seed.MaxParallel.ShouldBe(9, "clear-inherits");
        cleared.Effective.MaxParallel.ShouldBe(9, "clear-inherits");
        cleared.Effective.Roles.Single(role => role.Role == "Code").MaxParallel.ShouldBe(5, "clear-inherits");
        var inherited = await shop.ReadProjectAsync(shop.ProjectP);
        inherited.Revision.ShouldBe(2, "clear-inherits");
        inherited.Effective.MaxParallel.ShouldBe(9, "clear-inherits");
        inherited.Effective.Roles.Single(role => role.Role == "Code").MaxParallel.ShouldBe(5, "clear-inherits");
        inherited.Effective.Roles.Single(role => role.Role == "Code").MaxParallelSource.ShouldBe("default", "clear-inherits");
    }

    [Test]
    public async Task Interrupted_initialization_rolls_back_seed_and_history()
    {
        await using var shop = await DispatchConcurrencyShop.Open();
        await using (var db = shop.Db(new FailFirstCommitInterceptor()))
        {
            var thrown = await Should.ThrowAsync<InvalidOperationException>(
                () => shop.Service(db).EnsureInitializedAsync(CancellationToken.None));
            thrown.Message.ShouldBe("interrupted before import commit", "atomic-import");
        }

        await using (var db = shop.Db())
        {
            (await db.DispatchConcurrencySettings.CountAsync()).ShouldBe(0, "atomic-import");
            (await db.DispatchConcurrencyRevisions.CountAsync()).ShouldBe(0, "atomic-import");
        }

        shop.Bus.PublishedEvents.ShouldBeEmpty("atomic-import");

        var saved = await shop.ReadGlobalAsync();
        saved.Revision.ShouldBe(1, "atomic-import");
        saved.Seed.MaxParallel.ShouldBe(9, "atomic-import");
        saved.Seed.Roles.Single(role => role.Role == "Code").MaxParallel.ShouldBe(5, "atomic-import");
        saved.Provenance.ShouldBe("Migration", "atomic-import");
        await using var read = shop.Db();
        (await read.DispatchConcurrencySettings.CountAsync()).ShouldBe(1, "atomic-import");
        (await read.DispatchConcurrencyRevisions.CountAsync()).ShouldBe(1, "atomic-import");
        shop.Bus.PublishedEvents.Count.ShouldBe(1, "atomic-import");
        shop.Bus.PublishedEvents.Single().EventName.ShouldBe("DispatchConcurrencyChanged", "atomic-import");
    }

    private static AppDbContext NewDb(string connectionString) =>
        new(TestDbFixture.CreateDbContextOptions(connectionString));

    private static async Task ExpectUniqueAsync(string connectionString, Action<AppDbContext> arrange, string constraint)
    {
        await using var db = NewDb(connectionString);
        await using var tx = await db.Database.BeginTransactionAsync();
        arrange(db);
        var exception = await Should.ThrowAsync<DbUpdateException>(() => db.SaveChangesAsync());
        var postgres = exception.InnerException.ShouldBeOfType<PostgresException>();
        postgres.SqlState.ShouldBe(PostgresErrorCodes.UniqueViolation);
        postgres.ConstraintName.ShouldBe(constraint);
        await tx.RollbackAsync();
    }

    private static DispatchConcurrencySettings Settings(string scope, DateTime now) => new()
    {
        Id = Guid.NewGuid(),
        ScopeKey = scope,
        OverridesJson = "{}",
        Revision = 1,
        UpdatedAt = now,
        LastReason = "probe",
        LastProvenance = "Human",
    };

    private static DispatchConcurrencyRevision Revision(Guid settingsId, DateTime now) => new()
    {
        Id = Guid.NewGuid(),
        SettingsId = settingsId,
        Revision = 1,
        SnapshotJson = "{}",
        CreatedAt = now,
        Reason = "probe",
        Provenance = "Human",
    };

    private static Project Project(Guid id, string name, DateTime now) => new()
    {
        Id = id,
        Name = name,
        GitRepositoryUrl = $"https://example.test/{name}.git",
        CreatedAt = now,
        UpdatedAt = now,
    };

}
