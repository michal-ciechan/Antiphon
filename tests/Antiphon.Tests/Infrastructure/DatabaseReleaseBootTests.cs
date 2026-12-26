using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Data.Seeding;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Serilog.Core;
using Serilog.Events;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
[Category("Slow")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class DatabaseReleaseBootTests
{
    private const string Previous = "v1.20270310.2";
    private const string Current = "v2.20270311.0";

    [Test]
    public async Task Last_previous_release_upgrades_and_rollback_restamps_the_same_row(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = Open(schema);
        await PrepareAsync(db, ct);

        await StartAsync(schema, DatabaseRelease.FromBuild(Previous), ct);
        (await StampAsync(db, ct)).ShouldBe(Previous);
        await StartAsync(schema, new DatabaseRelease(Current, Previous), ct);
        (await StampAsync(db, ct)).ShouldBe(Current);
        await StartAsync(schema, DatabaseRelease.FromBuild(Previous), ct);
        (await StampAsync(db, ct)).ShouldBe(Previous);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Too_old_or_pre_stamp_installation_stops_before_migration_and_seed(bool stamped, CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = Open(schema);
        if (stamped)
        {
            await PrepareAsync(db, ct);
            await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO "DatabaseReleaseStamps" VALUES (TRUE, 'v1.20270310.1')
                """, ct);
        }
        else
        {
            await db.Database.ExecuteSqlRawAsync("""
                DROP TABLE IF EXISTS "DatabaseReleaseStamps";
                DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" LIKE '%_AddDatabaseReleaseStamp'
                """, ct);
        }
        var before = (await db.Database.GetAppliedMigrationsAsync(ct)).ToArray();
        (await db.TemplateGroups.AnyAsync(g => g.Id == DatabaseSeeder.BmadGroupId, ct)).ShouldBeFalse();

        await using var factory = new ReleaseHost(schema.ConnectionString, new DatabaseRelease(Current, Previous));
        var error = Should.Throw<InvalidOperationException>(() => factory.CreateClient());
        error.Message.ShouldContain("Start " + Previous + " first");
        (await db.Database.GetAppliedMigrationsAsync(ct)).ShouldBe(before);
        (await db.TemplateGroups.AnyAsync(g => g.Id == DatabaseSeeder.BmadGroupId, ct)).ShouldBeFalse();
        if (stamped)
            (await StampAsync(db, ct)).ShouldBe("v1.20270310.1");
        else
            error.Message.ShouldContain("major 0");
    }

    [Test]
    public async Task Default_checkout_boot_leaves_the_release_alone(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = Open(schema);
        await PrepareAsync(db, ct);
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO "DatabaseReleaseStamps" VALUES (TRUE, 'v1.20261202.0')
            """, ct);
        await StartAsync(schema, null, ct);
        (await StampAsync(db, ct)).ShouldBe("v1.20261202.0");
    }

    [Test]
    public async Task Rejected_stamp_warns_but_server_still_serves(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = Open(schema);
        await PrepareAsync(db, ct);
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE "DatabaseReleaseStamps" ADD CONSTRAINT reject_stamp CHECK (FALSE)
            """, ct);

        await using var factory = new ReleaseHost(schema.ConnectionString, new DatabaseRelease(Previous, null));
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/health/live", ct);
        response.EnsureSuccessStatusCode();
        factory.StampWarning.ShouldBeTrue();
        (await StampAsync(db, ct)).ShouldBeNull();
    }

    private static AppDbContext Open(IsolatedTestSchema schema) =>
        new(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));

    private static Task PrepareAsync(AppDbContext db, CancellationToken ct) =>
        db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS "DatabaseReleaseStamps" ("Id" boolean PRIMARY KEY, "Release" text NOT NULL)
            """, ct);

    private static Task<string?> StampAsync(AppDbContext db, CancellationToken ct) =>
        db.Database.SqlQueryRaw<string>("""SELECT "Release" AS "Value" FROM "DatabaseReleaseStamps" """)
            .SingleOrDefaultAsync(ct);

    private static async Task StartAsync(IsolatedTestSchema schema, DatabaseRelease? release, CancellationToken ct)
    {
        await using var factory = new ReleaseHost(schema.ConnectionString, release);
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/health/live", ct);
        response.EnsureSuccessStatusCode();
    }

    private sealed class ReleaseHost(string connectionString, DatabaseRelease? release)
        : AntiphonWebAppFactory, ILogEventSink
    {
        protected override string ConnectionString => connectionString;
        internal bool StampWarning { get; private set; }

        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            if (release is not null)
                services.AddSingleton(release);
            services.AddSingleton<ILogEventSink>(this);
        }

        public void Emit(LogEvent logEvent)
        {
            if (logEvent.Level == LogEventLevel.Warning && logEvent.RenderMessage().Contains("database-release-write-failed"))
                StampWarning = true;
        }
    }
}
