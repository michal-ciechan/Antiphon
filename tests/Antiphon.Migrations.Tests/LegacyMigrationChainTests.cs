using System.Data.Common;
using System.Text;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;
using static Antiphon.Migrations.Tests.BaselineEquivalenceTests;
using static Antiphon.Migrations.Tests.WholeMigrationHistoryTests;

namespace Antiphon.Migrations.Tests;

[Category("Integration")]
public sealed class LegacyMigrationChainTests
{
    private static readonly string[] ExpectedMigrationOrder =
    [
        "20261128220532_Baseline",
        "20261128222819_AddReviewPackTaskBinding",
        "20261129075621_BindReviewRepositoryIdentity",
        "20261129092214_AddDispatcherAdmissionReceipts",
    ];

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
    }

    [Test]
    public async Task Legacy_cutover_applies_the_review_migrations_in_order_and_preserves_existing_rows(CancellationToken ct)
    {
        await using var schema = await LegacyAsync(ct);
        await using var db = MigrationDatabase.Open(schema.ConnectionString);
        var taskId = Guid.NewGuid();
        var subjectId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var retiredNodeId = Guid.NewGuid();
        const string summary = "A renamed-file\nstatus antiphon/review not posted: from file name\nA next-file";

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "AgentTasks"
                ("Id", "RootTaskId", "Depth", "Title", "Goal", "Kind", "Role", "ModelLevel",
                 "Attempt", "MaxAttempts", "WorkingDirectory", "Ephemeral", "Status", "ReplyTo",
                 "ConcurrencyToken", "CreatedAt", "TokensIn", "TokensOut", "CostUsd")
            VALUES ({taskId}, {taskId}, 0, 'Legacy task', 'Legacy task', 0, 0, 0, 1, 1, '/synthetic',
                    false, 0, 0, {Guid.NewGuid()}, now(), 0, 0, 0);
            INSERT INTO "ReviewSubjects"
                ("Id", "Host", "Repo", "Title", "AuthorLogin", "OpenedByLogin", "BaseRef", "HeadRef",
                 "BaseSha", "HeadSha", "OwnerTeams", "OwnerUsers", "CreatedAt")
            VALUES ({subjectId}, 'GitHub', 'fixture/legacy', 'Legacy review', 'author', 'author', 'main',
                    'change', repeat('a', 40), repeat('b', 40), ARRAY[]::text[], ARRAY[]::text[], now());
            INSERT INTO "ReviewRuns"
                ("Id", "SubjectId", "Status", "Stage", "Round", "BotOnlyRounds", "CostUsd",
                 "Categories", "WorkflowName", "StartedAt", "UpdatedAt")
            VALUES ({runId}, {subjectId}, 'Running', 'Intake', 1, 0, 0, ARRAY[]::text[], 'pr-review', now(), now());
            INSERT INTO "ReviewNodeExecutions"
                ("Id", "RunId", "NodeId", "Iteration", "Sequence", "Kind", "Status", "InputTokens",
                 "OutputTokens", "CostUsd", "Summary")
            VALUES ({Guid.NewGuid()}, {runId}, 'delta', 1, 1, 'Code', 'Succeeded', 0, 0, 0, {summary});
            """, ct);

        LegacyMigrationChain.EnsureBaselineRecorded(db, NullLogger.Instance);
        var migrations = db.Database.GetMigrations().ToArray();
        migrations.Take(ExpectedMigrationOrder.Length).ShouldBe(ExpectedMigrationOrder);
        (await db.Database.GetPendingMigrationsAsync(ct)).ShouldBe(migrations.Skip(1));
        await db.GetService<IMigrator>().MigrateAsync(ExpectedMigrationOrder[^1], ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "ReviewNodeExecutions"
                ("Id", "RunId", "NodeId", "Iteration", "Sequence", "Kind", "Status", "ItemKey",
                 "InputTokens", "OutputTokens", "CostUsd", "CompletedAt", "Summary")
            VALUES ({retiredNodeId}, {runId}, 'reviewer', 1, 2, 'Agent', 'Superseded', 'fixture',
                    0, 0, 0, now(), 'superseded by iteration 2');
            """, ct);
        await db.Database.MigrateAsync(ct);

        (await db.Database.GetAppliedMigrationsAsync(ct)).ShouldBe(LegacyMigrationChain.LegacyIds.Concat(migrations));
        var task = await db.AgentTasks.SingleAsync(item => item.Id == taskId, ct);
        task.Title.ShouldBe("Legacy task");
        task.ReviewerRunId.ShouldBeNull();
        task.ReviewerNodeId.ShouldBeNull();
        task.ReviewerAttempt.ShouldBeNull();
        var subject = await db.ReviewSubjects.SingleAsync(item => item.Id == subjectId, ct);
        subject.Repo.ShouldBe("fixture/legacy");
        subject.ProviderRepositoryKey.ShouldBeNull();
        var execution = await db.ReviewNodeExecutions.SingleAsync(item => item.RunId == runId && item.NodeId == "delta", ct);
        execution.Summary.ShouldBe(summary);
        execution.Warnings.ShouldBeNull();
        var retired = await db.ReviewNodeExecutions.SingleAsync(item => item.Id == retiredNodeId, ct);
        retired.Status.ShouldBe(ReviewNodeStatus.Skipped);
        retired.Outcome.ShouldBe(ReviewNodeExecution.SupersededOutcome);
        retired.Summary.ShouldBe("superseded by iteration 2");
        retired.CompletedAt.ShouldNotBeNull();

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
        await using var db = MigrationDatabase.Open(schema.ConnectionString);
        LegacyMigrationChain.EnsureBaselineRecorded(db, NullLogger.Instance);
        await db.Database.MigrateAsync(ct);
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

        await StartAsync(schema, ct);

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
    public async Task Interrupted_first_install_can_resume_before_and_after_migrations(CancellationToken ct)
    {
        await using var schema = await MigrationDatabase.CreateEmptyAsync(ct);
        var release = new DatabaseRelease("v2.20270311.0", "v1.20270310.2");
        await using (var first = MigrationDatabase.Open(schema.ConnectionString))
            LegacyMigrationChain.EnsureBaselineRecorded(first, NullLogger.Instance, release);

        // Simulate process loss on both sides of Migrate, before any startup conversion or final stamp.
        await using (var retry = MigrationDatabase.Open(schema.ConnectionString))
        {
            (await retry.Database.GetAppliedMigrationsAsync(ct)).ShouldBeEmpty();
            DatabaseRelease.ReadStamp(retry).ShouldBe("installing v2.20270311.0");
            LegacyMigrationChain.EnsureBaselineRecorded(retry, NullLogger.Instance, release);
            await retry.Database.MigrateAsync(ct);
        }

        await using var next = MigrationDatabase.Open(schema.ConnectionString);
        (await next.Database.GetPendingMigrationsAsync(ct)).ShouldBeEmpty();
        LegacyMigrationChain.EnsureBaselineRecorded(next, NullLogger.Instance, release);
        next.DatabaseReleaseStamps.Single().Release.ShouldBe("installing v2.20270311.0");
        release.TryRecord(next, NullLogger.Instance);
        DatabaseRelease.ReadStamp(next).ShouldBe("v2.20270311.0");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Killed_between_baseline_tables_and_history_can_start_again(bool tagged, CancellationToken ct)
    {
        await using var schema = await MigrationDatabase.CreateEmptyAsync(ct);
        var release = tagged ? new DatabaseRelease("v2.20270311.0", "v1.20270310.2") : null;
        await using (var first = MigrationDatabase.Open(schema.ConnectionString, new StopBeforeBaselineHistory()))
        {
            LegacyMigrationChain.EnsureBaselineRecorded(first, NullLogger.Instance, release);
            await Should.ThrowAsync<StopBeforeBaselineHistoryException>(() => first.Database.MigrateAsync(ct));
        }

        await using (var stopped = MigrationDatabase.Open(schema.ConnectionString))
            (await stopped.Database.GetAppliedMigrationsAsync(ct)).ShouldNotContain(BaselineId);

        await using var retry = MigrationDatabase.Open(schema.ConnectionString);
        LegacyMigrationChain.EnsureBaselineRecorded(retry, NullLogger.Instance, release);
        await retry.Database.MigrateAsync(ct);

        (await retry.Database.GetPendingMigrationsAsync(ct)).ShouldBeEmpty();
        (await retry.Database.GetAppliedMigrationsAsync(ct)).ShouldContain(BaselineId);
        if (tagged)
            DatabaseRelease.ReadStamp(retry).ShouldBe("installing v2.20270311.0");
    }

    private const string BaselineId = "20261128220532_Baseline";

    private sealed class StopBeforeBaselineHistoryException : Exception
    {
        public StopBeforeBaselineHistoryException()
            : base("stopped between baseline tables and history")
        {
        }
    }

    private sealed class StopBeforeBaselineHistory : DbCommandInterceptor
    {
        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        {
            StopIfBaselineHistory(command);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            StopIfBaselineHistory(command);
            return new ValueTask<InterceptionResult<int>>(result);
        }

        private static void StopIfBaselineHistory(DbCommand command)
        {
            var sql = command.CommandText;
            if (sql.Contains(BaselineId, StringComparison.Ordinal)
                && sql.Contains("__EFMigrationsHistory", StringComparison.Ordinal)
                && sql.Contains("INSERT", StringComparison.Ordinal))
                throw new StopBeforeBaselineHistoryException();
        }
    }

    [Test]
    public async Task Fresh_database_records_the_baseline_and_all_later_migrations(CancellationToken ct)
    {
        await using var schema = await MigrationDatabase.CreateEmptyAsync(ct);
        await using var db = MigrationDatabase.Open(schema.ConnectionString);

        LegacyMigrationChain.EnsureBaselineRecorded(db, NullLogger.Instance);
        await db.Database.MigrateAsync(ct);

        var migrations = db.Database.GetMigrations().ToArray();
        migrations.Take(ExpectedMigrationOrder.Length).ShouldBe(ExpectedMigrationOrder);
        (await db.Database.GetAppliedMigrationsAsync(ct)).ShouldBe(migrations);
    }

    private static Task<int> DeleteAsync(AppDbContext db, string id, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync(
            $"""DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" = {id}""", ct);

    private static async Task StartAsync(IsolatedTestSchema schema, CancellationToken ct)
    {
        await using (var db = MigrationDatabase.Open(schema.ConnectionString))
            LegacyMigrationChain.EnsureBaselineRecorded(db, NullLogger.Instance);

        var commands = new MigrationCommands();
        await using var migrator = MigrationDatabase.Open(schema.ConnectionString, commands);
        await migrator.Database.MigrateAsync(ct);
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
