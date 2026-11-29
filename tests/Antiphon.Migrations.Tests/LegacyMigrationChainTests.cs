using System.Text;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;
using static Antiphon.Migrations.Tests.BaselineEquivalenceTests;
using static Antiphon.Migrations.Tests.WholeMigrationHistoryTests;

namespace Antiphon.Migrations.Tests;

[Category("Integration")]
public sealed class LegacyMigrationChainTests
{
    [Test]
    public async Task Full_chain_records_one_baseline_without_DDL_and_preserves_rollback(CancellationToken ct)
    {
        await using var schema = await LegacyAsync(ct);
        await using var db = MigrationDatabase.Open(schema.ConnectionString);
        var ledger = await LedgerAsync(db, ct);
        var before = await CaptureAsync(schema, ct);
        var baseline = db.Database.GetMigrations().First();

        LegacyMigrationChain.EnsureBaselineRecorded(db, NullLogger.Instance);

        var after = await LedgerAsync(db, ct);
        after.Count.ShouldBe(ledger.Count + 1);
        after.Take(ledger.Count).ShouldBe(ledger);
        var applied = (await db.Database.GetAppliedMigrationsAsync(ct)).ToArray();
        applied.ShouldBe(LegacyMigrationChain.LegacyIds.Append(baseline));
        // The old assembly only tests for the presence of its own IDs.
        LegacyMigrationChain.LegacyIds.Except(applied).ShouldBeEmpty();
        Differences(before, await CaptureAsync(schema, ct)).ShouldBeEmpty();

        await db.Database.MigrateAsync(ct);
        (await db.Database.GetAppliedMigrationsAsync(ct))
            .ShouldBe(LegacyMigrationChain.LegacyIds.Concat(db.Database.GetMigrations()));
        await using var fresh = await MigrationDatabase.CloneTipAsync();
        await using var freshDb = MigrationDatabase.Open(fresh.ConnectionString);
        (await CatalogAsync(db, ct)).ShouldBe(await CatalogAsync(freshDb, ct));
    }

    [Test]
    [Arguments("all")]
    [Arguments("partial")]
    [Arguments("none")]
    public async Task Recorded_baseline_is_trusted_and_starting_again_is_a_no_op(string history, CancellationToken ct)
    {
        await using var schema = await LegacyAsync(ct);
        await StartAsync(schema, ct);
        await using var db = MigrationDatabase.Open(schema.ConnectionString);
        if (history == "partial")
            await DeleteAsync(db, LegacyMigrationChain.LegacyTip, ct);
        if (history == "none")
        {
            var legacyIds = LegacyMigrationChain.LegacyIds.ToArray();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" = ANY({legacyIds})""", ct);
        }
        var ledger = await LedgerAsync(db, ct);
        var before = await CaptureAsync(schema, ct);

        await StartAsync(schema, ct, assertLedgerOnly: true);

        (await LedgerAsync(db, ct)).ShouldBe(ledger);
        Differences(before, await CaptureAsync(schema, ct)).ShouldBeEmpty();
    }

    [Test]
    [Arguments("tip")]
    [Arguments("middle")]
    [Arguments("empty")]
    public async Task Incomplete_history_refuses_before_changing_schema_ledger_or_data(string history, CancellationToken ct)
    {
        await using var schema = await LegacyAsync(ct, beforeTip: history == "tip");
        await using var db = MigrationDatabase.Open(schema.ConnectionString);
        var missing = history == "tip" ? LegacyMigrationChain.LegacyTip : LegacyMigrationChain.LegacyIds[121];
        if (history == "tip")
        {
            (await db.Database.SqlQueryRaw<bool>("""
                SELECT EXISTS (
                    SELECT 1 FROM information_schema.columns
                    WHERE table_name = 'ReviewNodeExecutions' AND column_name = 'Warnings'
                ) AS "Value"
                """).SingleAsync(ct)).ShouldBeFalse();
        }
        if (history == "middle")
            await DeleteAsync(db, missing, ct);
        if (history == "empty")
            await db.Database.ExecuteSqlRawAsync("""TRUNCATE "__EFMigrationsHistory" """, ct);

        var ledger = await LedgerAsync(db, ct);
        var before = await CaptureAsync(schema, ct);
        var error = Should.Throw<InvalidOperationException>(() =>
            LegacyMigrationChain.EnsureBaselineRecorded(db, NullLogger.Instance));
        error.Message.ShouldStartWith("legacy-chain-incomplete:");
        error.Message.ShouldContain(missing);
        error.Message.ShouldContain($"Start {LegacyMigrationChain.MinimumVersion} once to finish the legacy migrations");
        (await LedgerAsync(db, ct)).ShouldBe(ledger);
        Differences(before, await CaptureAsync(schema, ct)).ShouldBeEmpty();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Unrecognized_history_refuses_before_changing_schema_ledger_or_data(bool keepLegacyRows, CancellationToken ct)
    {
        await using var schema = await LegacyAsync(ct);
        await using var db = MigrationDatabase.Open(schema.ConnectionString);
        if (!keepLegacyRows)
            await db.Database.ExecuteSqlRawAsync("""TRUNCATE "__EFMigrationsHistory" """, ct);
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
            VALUES ('20990101000000_UnknownMigration', '9.0.20')
            """, ct);
        var ledger = await LedgerAsync(db, ct);
        var before = await CaptureAsync(schema, ct);

        var error = Should.Throw<InvalidOperationException>(() =>
            LegacyMigrationChain.EnsureBaselineRecorded(db, NullLogger.Instance));
        error.Message.ShouldStartWith("legacy-chain-incomplete:");
        error.Message.ShouldContain("Unknown IDs: 20990101000000_UnknownMigration.");
        error.Message.ShouldContain(keepLegacyRows ? "after the expected tip " + LegacyMigrationChain.LegacyTip : "neither the legacy chain nor the baseline");
        error.Message.ShouldContain($"start {LegacyMigrationChain.MinimumVersion} once");
        (await LedgerAsync(db, ct)).ShouldBe(ledger);
        Differences(before, await CaptureAsync(schema, ct)).ShouldBeEmpty();
    }

    [Test]
    public async Task Fresh_database_records_the_baseline_and_current_migrations(CancellationToken ct)
    {
        await using var schema = await MigrationDatabase.CreateEmptyAsync(ct);
        await using var db = MigrationDatabase.Open(schema.ConnectionString);

        LegacyMigrationChain.EnsureBaselineRecorded(db, NullLogger.Instance);
        await db.Database.MigrateAsync(ct);

        (await db.Database.GetAppliedMigrationsAsync(ct)).ShouldBe(db.Database.GetMigrations());
    }

    private static Task<int> DeleteAsync(AppDbContext db, string id, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync(
            $"""DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" = {id}""", ct);

    private static async Task StartAsync(IsolatedTestSchema schema, CancellationToken ct, bool assertLedgerOnly = false)
    {
        await using (var db = MigrationDatabase.Open(schema.ConnectionString))
            LegacyMigrationChain.EnsureBaselineRecorded(db, NullLogger.Instance);

        var commands = new MigrationCommands();
        await using var migrator = MigrationDatabase.Open(schema.ConnectionString, commands);
        await migrator.Database.MigrateAsync(ct);
        if (assertLedgerOnly)
            commands.AssertLedgerOnly();
    }

    private static async Task<IsolatedTestSchema> LegacyAsync(CancellationToken ct, bool beforeTip = false)
    {
        var schema = await MigrationDatabase.CreateEmptyAsync(ct);
        try
        {
            var sql = (await File.ReadAllTextAsync(FixtureSql, ct)).ReplaceLineEndings("\n");
            if (beforeTip)
            {
                const string tipStart = """
                    SET LOCAL lock_timeout = '5s';

                    ALTER TABLE "ReviewNodeExecutions" ADD "Warnings" text[];
                    """;
                var boundary = sql.LastIndexOf(tipStart.ReplaceLineEndings("\n"), StringComparison.Ordinal);
                boundary.ShouldBeGreaterThan(0);
                sql = sql[..boundary] + "COMMIT;\n";
            }
            await MigrationDatabase.ApplySqlFixtureAsync(schema, Encoding.UTF8.GetBytes(sql), ct);
            return schema;
        }
        catch
        {
            await schema.DisposeAsync();
            throw;
        }
    }
}
