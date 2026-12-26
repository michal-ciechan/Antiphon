using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Migrations.Tests;

[Category("Integration")]
[MigrationTarget(Target, needsPredecessor: true)]
public sealed class DatabaseReleaseMigrationTests
{
    private const string Target = "20261226111427_AddDatabaseReleaseStamp";

    [Test]
    public async Task Migration_provides_storage_without_claiming_a_release_has_started(CancellationToken ct)
    {
        await using var schema = await MigrationDatabase.ClonePredecessorAsync(Target, ct);
        await using var db = MigrationDatabase.Open(schema.ConnectionString);
        var predecessor = (await db.Database.GetAppliedMigrationsAsync(ct)).Last();

        await db.Database.MigrateAsync(Target, ct);
        (await db.Database.SqlQueryRaw<bool>("""
            SELECT to_regclass('"DatabaseReleaseStamps"') IS NOT NULL AS "Value"
            """).SingleAsync(ct)).ShouldBeTrue();
        (await db.Database.SqlQueryRaw<int>("""
            SELECT count(*)::integer AS "Value" FROM "DatabaseReleaseStamps"
            """).SingleAsync(ct)).ShouldBe(0);

        await db.Database.MigrateAsync(predecessor, ct);
        (await db.Database.SqlQueryRaw<bool>("""
            SELECT to_regclass('"DatabaseReleaseStamps"') IS NULL AS "Value"
            """).SingleAsync(ct)).ShouldBeTrue();
    }

    [Test]
    public async Task Downgrade_preserves_a_recorded_release_and_history(CancellationToken ct)
    {
        await using var schema = await MigrationDatabase.ClonePredecessorAsync(Target, ct);
        await using var db = MigrationDatabase.Open(schema.ConnectionString);
        var predecessor = (await db.Database.GetAppliedMigrationsAsync(ct)).Last();
        await db.Database.MigrateAsync(Target, ct);
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO "DatabaseReleaseStamps" ("Id", "Release") VALUES (TRUE, 'v1.20261225.0')
            """, ct);

        var failure = await Should.ThrowAsync<InvalidOperationException>(() => db.Database.MigrateAsync(predecessor, ct));
        var error = failure.InnerException.ShouldBeOfType<PostgresException>();
        error.SqlState.ShouldBe("55000");
        error.MessageText.ShouldContain("preserve the database release stamp");
        (await db.Database.GetAppliedMigrationsAsync(ct)).Last().ShouldBe(Target);
        (await db.Database.SqlQueryRaw<string>("""
            SELECT "Release" AS "Value" FROM "DatabaseReleaseStamps"
            """).SingleAsync(ct)).ShouldBe("v1.20261225.0");
    }
}
