using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Migrations.Tests;

[Category("Integration")]
[MigrationTarget(Target, needsPredecessor: true)]
public sealed class AddReviewApprovalIntentsMigrationTests
{
    private const string Target = "20261222134820_AddReviewApprovalIntents";

    [Test]
    public async Task C2294_ApprovalIntentsUpgrade(CancellationToken ct)
    {
        using var metadata = MigrationDatabase.Open("Host=localhost;Database=metadata_only");
        metadata.Database.GetMigrations().Count(id => id.EndsWith("_AddReviewApprovalIntents", StringComparison.Ordinal))
            .ShouldBe(1, "approval intent migration");
        await using var schema = await MigrationDatabase.ClonePredecessorAsync(Target, ct);
        await using var db = MigrationDatabase.Open(schema.ConnectionString);
        const string key = "https://github.example/api/v3/|2294";
        var now = DateTime.UtcNow;
        var approved = Guid.NewGuid();
        var head = new string('a', 40);
        foreach (var (id, status, pr) in new[] { (approved, ReviewRunStatus.Approved, 1), (Guid.NewGuid(), ReviewRunStatus.Running, 2) })
        {
            var subject = new ReviewSubject
            {
                Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = "org/test", PrNumber = pr, ProviderRepositoryKey = key,
                HeadSha = head, BaseSha = new string('b', 40), HeadRef = "feature", BaseRef = "main", CreatedAt = now,
            };
            await MigrationDatabase.InsertAsync(db, ct, subject, new ReviewRun
            {
                Id = id, SubjectId = subject.Id, Status = status, Round = 1, CostUsd = 0.25m, WorkflowName = "pr-review",
                GitHubRepositoryKey = key, GitHubPrNumber = pr, StartedAt = now, UpdatedAt = now,
            }, new ReviewNodeExecution
            {
                Id = Guid.NewGuid(), RunId = id, Iteration = 1, Sequence = 1, NodeId = "approve", StartedAt = now,
                Status = ReviewNodeStatus.Succeeded, CostUsd = 0.25m, Kind = ReviewNodeKind.Code,
            });
        }

        var before = await RowsAsync(db, ct);
        await db.Database.MigrateAsync(Target, ct);
        await using var read = MigrationDatabase.Open(schema.ConnectionString);
        (await RowsAsync(read, ct)).ShouldBe(before, "preserved");
        (await read.ReviewApprovalIntents.CountAsync(ct)).ShouldBe(0, "preserved");
        var indexes = await read.Database.SqlQuery<string>($"""
            SELECT pg_get_indexdef(indexrelid) AS "Value" FROM pg_index
            WHERE indrelid = '"ReviewApprovalIntents"'::regclass AND indisvalid
            """).ToListAsync(ct);
        indexes.ShouldContain(i => i.Contains("""("RepositoryKey", "Sha", "Sequence" DESC)"""));
        indexes.ShouldContain(i => i.Contains("""("NextAttemptAt", "Sequence")"""));
        async Task<long> InsertAsync(string state)
        {
            var intent = new ReviewApprovalIntent
            {
                RunId = approved, Iteration = 1, HostId = "github", RepositoryKey = key, Repo = "org/test", PrNumber = 1,
                Sha = head, State = state, Description = state, NextAttemptAt = now,
            };
            read.Add(intent);
            await read.SaveChangesAsync(ct);
            return intent.Sequence;
        }
        var first = await InsertAsync("Success");
        first.ShouldBeGreaterThan(0);
        (await InsertAsync("Pending")).ShouldBeGreaterThan(first);
    }

    private static Task<List<string>> RowsAsync(AppDbContext db, CancellationToken ct) =>
        db.Database.SqlQuery<string>($"""
            SELECT row_to_json(t)::text AS "Value" FROM (
                SELECT * FROM "ReviewRuns" ORDER BY "Id"
            ) t UNION ALL SELECT row_to_json(n)::text FROM "ReviewNodeExecutions" n ORDER BY 1
            """).ToListAsync(ct);
}
