using System.Text.Json.Nodes;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Migrations.Tests;

/// <summary>
/// CARD-2309 R-3: the executor claim fence's column is additive. Up adds <c>ReviewRuns.ExecutorClaimId</c> as a nullable <c>uuid</c>
/// with no default and no backfill, so every existing run (and every run an older server claims) reads as unclaimed, and every other
/// column and row is kept. Down drops only that column. Production never runs Down; the test pins that a rollback keeps the data.
/// </summary>
[Category("Integration")]
[MigrationTarget(Target, needsPredecessor: true)]
public sealed class AddReviewRunExecutorClaimMigrationTests
{
    private const string Target = "20261219225653_AddReviewRunExecutorClaim";
    private static readonly DateTime At = new(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task C2309_Up_adds_a_null_claim_to_existing_runs_and_keeps_every_row(CancellationToken ct)
    {
        await using var schema = await MigrationDatabase.ClonePredecessorAsync(Target, ct);
        await using var db = MigrationDatabase.Open(schema.ConnectionString);
        var seed = await SeedAsync(db, ct);
        var runsBefore = await RowsAsync(db, "ReviewRuns", ct);
        var nodesBefore = await RowsAsync(db, "ReviewNodeExecutions", ct);

        await db.Database.MigrateAsync(Target, ct);

        await using var read = MigrationDatabase.Open(schema.ConnectionString);
        var runs = await read.ReviewRuns.AsNoTracking().Where(r => seed.Contains(r.Id)).ToListAsync(ct);
        runs.Count.ShouldBe(2);
        foreach (var run in runs)
            run.ExecutorClaimId.ShouldBeNull($"the existing {run.Status} run reads as unclaimed");
        (await ColumnAsync(read, ct)).ShouldBe(("uuid", "YES", null), "nullable uuid, no default");
        (await RowsAsync(read, "ReviewRuns", ct, without: "ExecutorClaimId")).ShouldBe(runsBefore, "every other run column is kept");
        (await RowsAsync(read, "ReviewNodeExecutions", ct)).ShouldBe(nodesBefore);
    }

    [Test]
    public async Task C2309_Down_drops_only_the_claim_column_and_keeps_every_row(CancellationToken ct)
    {
        await using var schema = await MigrationDatabase.ClonePredecessorAsync(Target, ct);
        await using var db = MigrationDatabase.Open(schema.ConnectionString);
        var seed = await SeedAsync(db, ct);
        var predecessor = (await db.Database.GetAppliedMigrationsAsync(ct)).Last();
        var runsBefore = await RowsAsync(db, "ReviewRuns", ct);
        var nodesBefore = await RowsAsync(db, "ReviewNodeExecutions", ct);
        await db.Database.MigrateAsync(Target, ct);
        var claimed = seed[0];
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE "ReviewRuns" SET "ExecutorClaimId" = {Guid.NewGuid()} WHERE "Id" = {claimed}""", ct);

        await db.Database.MigrateAsync(predecessor, ct);

        await using var read = MigrationDatabase.Open(schema.ConnectionString);
        (await ColumnAsync(read, ct)).ShouldBeNull("Down drops the claim column");
        (await RowsAsync(read, "ReviewRuns", ct)).ShouldBe(runsBefore, "every other run column and row is kept");
        (await RowsAsync(read, "ReviewNodeExecutions", ct)).ShouldBe(nodesBefore);
    }

    /// <summary>A Running and a Queued run with a node each, seeded at the predecessor (no claim column yet).</summary>
    private static async Task<Guid[]> SeedAsync(AppDbContext db, CancellationToken ct)
    {
        var subject = new ReviewSubject
        {
            Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = "org/c2309", PrNumber = 2309, Title = "t", AuthorLogin = "octocat",
            OpenedByLogin = "octocat", BaseRef = "main", HeadRef = "feat", BaseSha = new string('a', 40), HeadSha = new string('b', 40),
            CreatedAt = At,
        };
        List<object> rows = [subject];
        var ids = new List<Guid>();
        foreach (var (status, cost) in new[] { (ReviewRunStatus.Running, 0.0042m), (ReviewRunStatus.Queued, 1.5m) })
        {
            var run = new ReviewRun
            {
                Id = Guid.NewGuid(), SubjectId = subject.Id, Status = status, Stage = ReviewStage.Verify, Round = 2, CostUsd = cost,
                WorkflowName = "pr-review", GitHubPrNumber = 2309, StartedAt = At, UpdatedAt = At.AddMinutes(1),
            };
            rows.Add(run);
            rows.Add(new ReviewNodeExecution
            {
                Id = Guid.NewGuid(), RunId = run.Id, NodeId = "verify", Iteration = 1, Sequence = 9, Kind = ReviewNodeKind.Decision,
                Status = ReviewNodeStatus.Running, StartedAt = At, CostUsd = cost, OutputJson = """{"decisionCalls":[]}""",
            });
            ids.Add(run.Id);
        }

        await MigrationDatabase.InsertAsync(db, ct, [.. rows]);
        return [.. ids];
    }

    private static async Task<(string Type, string Nullable, string? Default)?> ColumnAsync(AppDbContext db, CancellationToken ct)
    {
        var rows = await db.Database.SqlQuery<ColumnRow>($"""
            SELECT data_type AS "Type", is_nullable AS "Nullable", column_default AS "Default" FROM information_schema.columns
            WHERE table_schema = current_schema() AND table_name = 'ReviewRuns' AND column_name = 'ExecutorClaimId'
            """).ToListAsync(ct);
        return rows.SingleOrDefault() is { } row ? (row.Type, row.Nullable, row.Default) : null;
    }

    private sealed record ColumnRow(string Type, string Nullable, string? Default);

    /// <summary>Every row of <paramref name="table"/> as its JSON (every column), ordered by id, optionally without one column.</summary>
    private static async Task<List<string>> RowsAsync(AppDbContext db, string table, CancellationToken ct, string? without = null)
    {
        var json = await db.Database.SqlQueryRaw<string>(
            $"""SELECT row_to_json(t)::text AS "Value" FROM "{table}" t ORDER BY "Id" """).ToListAsync(ct);
        return json.Select(text =>
        {
            var row = JsonNode.Parse(text)!.AsObject();
            if (without is not null)
                row.Remove(without).ShouldBeTrue($"{table} has {without}");
            return row.ToJsonString();
        }).ToList();
    }
}
