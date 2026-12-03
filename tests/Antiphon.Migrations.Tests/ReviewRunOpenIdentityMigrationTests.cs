using System.Text.Json;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Migrations.Tests;

/// <summary>
/// GH-56 S2: the migration closes duplicate open runs of one pull request (keeping the newest) and
/// walked open GitHub runs without a captured repository identity (D-8), keeps every row and writes a
/// review-run-close audit node, then enforces one open run per identity and PR number.
/// </summary>
[Category("Integration")]
[MigrationTarget(Target, needsPredecessor: true)]
public sealed class ReviewRunOpenIdentityMigrationTests
{
    private const string Target = "20261130123310_EnforceOneOpenReviewRunPerPullRequest";
    private const string Key = "https://github.example/api/v3/|5601";
    private const string OtherKey = "https://github.example/api/v3/|5602";

    [Test]
    public async Task Up_closes_duplicate_and_legacy_open_runs_and_keeps_history(CancellationToken ct)
    {
        await using var schema = await MigrationDatabase.ClonePredecessorAsync(Target, ct);
        await using var db = MigrationDatabase.Open(schema.ConnectionString);
        var start = DateTime.UtcNow.AddDays(-1);

        // Three open runs and one closed run of Key#56; the newest open run is kept.
        var closedEarlier = await SeedAsync(db, "GitHub", Key, 56, "Closed", start, walked: true, ct);
        var failed = await SeedAsync(db, "GitHub", Key, 56, "Failed", start.AddMinutes(1), walked: true, ct);
        var awaiting = await SeedAsync(db, "GitHub", Key, 56, "AwaitingFixes", start.AddMinutes(2), walked: true, ct);
        var keeper = await SeedAsync(db, "GitHub", Key, 56, "AtGate", start.AddMinutes(3), walked: true, ct);
        var otherRepository = await SeedAsync(db, "GitHub", OtherKey, 56, "Queued", start.AddMinutes(4), walked: true, ct);
        var legacy = await SeedAsync(db, "GitHub", null, 57, "AwaitingFixes", start.AddMinutes(5), walked: true, ct);
        var legacyMerged = await SeedAsync(db, "GitHub", null, 58, "Merged", start.AddMinutes(6), walked: true, ct);
        var demo = await SeedAsync(db, "GitHub", null, 59, "AtGate", start.AddMinutes(7), walked: false, ct);
        var local = await SeedAsync(db, "Local", null, null, "Queued", start.AddMinutes(8), walked: true, ct);
        var gate = Guid.NewGuid();
        var reviewer = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "ReviewGates" ("Id", "RunId", "Kind", "Iteration", "Status", "OpenedAt", "Reasons")
            VALUES ({gate}, {awaiting}, 'ReviewGate', 1, 'Unassigned', {start}, ARRAY['fixture']);
            INSERT INTO "ReviewNodeExecutions"
                ("Id", "RunId", "NodeId", "Iteration", "Sequence", "Kind", "Status", "ItemKey", "InputTokens", "OutputTokens", "CostUsd")
            VALUES ({reviewer}, {awaiting}, 'reviewers', 1, 2, 'Agent', 'Waiting', 'correctness', 0, 0, 0);
            """, ct);

        await db.Database.MigrateAsync(Target, ct);

        // Project only the columns used by the assertions. The current EF model includes columns added after Target.
        var runs = await db.ReviewRuns.AsNoTracking()
            .Select(r => new { r.Id, r.Status, r.Stage, r.WaitingOn, r.GitHubRepositoryKey, r.GitHubPrNumber })
            .ToDictionaryAsync(r => r.Id, ct);
        runs.Count.ShouldBe(9, "every run is kept");
        (await db.ReviewSubjects.CountAsync(ct)).ShouldBe(9);
        runs.Values.Where(r => r.Status != ReviewRunStatus.Closed).Select(r => r.Id).Order()
            .ShouldBe(new[] { keeper, otherRepository, legacyMerged, demo, local }.Order());
        foreach (var id in new[] { closedEarlier, failed, awaiting, keeper })
            (runs[id].GitHubRepositoryKey, runs[id].GitHubPrNumber).ShouldBe((Key, (int?)56));
        (runs[legacy].GitHubRepositoryKey, runs[local].GitHubPrNumber).ShouldBe(((string?)null, (int?)null));
        (runs[awaiting].Stage, runs[awaiting].WaitingOn).ShouldBe((ReviewStage.Done, (ReviewWaitingOn?)null));

        var audits = await db.ReviewNodeExecutions.AsNoTracking()
            .Where(n => n.NodeId == "review-run-close")
            .Select(n => new { n.RunId, n.OutputJson })
            .ToListAsync(ct);
        audits.Select(a => a.RunId).Order().ShouldBe(new[] { failed, awaiting, legacy }.Order());
        foreach (var audit in audits)
        {
            using var output = JsonDocument.Parse(audit.OutputJson!);
            output.RootElement.GetProperty("actor").GetString().ShouldBe("system:migration");
            var superseded = output.RootElement.TryGetProperty("supersededByRunId", out var by) ? by.GetGuid() : (Guid?)null;
            superseded.ShouldBe(audit.RunId == legacy ? null : (Guid?)keeper);
        }
        JsonDocument.Parse(audits.Single(a => a.RunId == awaiting).OutputJson!).RootElement
            .GetProperty("previousStatus").GetString().ShouldBe("AwaitingFixes");

        var closedGate = await db.ReviewGates.AsNoTracking()
            .Where(g => g.Id == gate)
            .Select(g => new { g.Status, g.Reasons })
            .SingleAsync(ct);
        closedGate.Status.ShouldBe(ReviewQueueItemStatus.Done);
        closedGate.Reasons.ShouldBe(new[] { "fixture", "closed: superseded by duplicate-intake cleanup" });
        var retired = await db.ReviewNodeExecutions.AsNoTracking()
            .Where(n => n.Id == reviewer)
            .Select(n => new { n.Status, n.Outcome })
            .SingleAsync(ct);
        (retired.Status, retired.Outcome).ShouldBe((ReviewNodeStatus.Skipped, ReviewNodeExecution.SupersededOutcome));

        // The index now refuses a second open run of Key#56 and still allows a closed one.
        var duplicate = await Should.ThrowAsync<PostgresException>(() =>
            SeedAsync(db, "GitHub", Key, 56, "Queued", start.AddMinutes(9), walked: false, ct, backfilled: true));
        (duplicate.SqlState, duplicate.ConstraintName).ShouldBe((PostgresErrorCodes.UniqueViolation, AppDbContext.OpenReviewRunIndex));
        await SeedAsync(db, "GitHub", Key, 56, "Closed", start.AddMinutes(9), walked: false, ct, backfilled: true);

        await Should.ThrowAsync<NotSupportedException>(() => db.Database.MigrateAsync("20261130111006_AcknowledgeReviewPollingCommands", ct));
    }

    private static async Task<Guid> SeedAsync(AppDbContext db, string host, string? key, int? number, string status, DateTime at,
        bool walked, CancellationToken ct, bool backfilled = false)
    {
        var subject = Guid.NewGuid();
        var run = Guid.NewGuid();
        var head = walked ? new string('b', 40) : null;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($$"""
            INSERT INTO "ReviewSubjects"
                ("Id", "Host", "Repo", "ProviderRepositoryKey", "PrNumber", "Title", "AuthorLogin", "OpenedByLogin", "BaseRef", "HeadRef",
                 "BaseSha", "HeadSha", "OwnerTeams", "OwnerUsers", "CreatedAt")
            VALUES ({{subject}}, {{host}}, 'acme/widgets', {{key}}, {{number}}, 'Fix the lease', 'author', 'author', 'main', 'fix', '', '', '{}', '{}', {{at}});
            INSERT INTO "ReviewRuns"
                ("Id", "SubjectId", "Status", "Stage", "Round", "BotOnlyRounds", "CostUsd", "Categories", "WorkflowName", "StartedAt", "UpdatedAt")
            VALUES ({{run}}, {{subject}}, {{status}}, 'Review', 1, 0, 0, '{}', 'pr-review', {{at}}, {{at}});
            INSERT INTO "ReviewIterations" ("Id", "RunId", "Iteration", "Round", "Trigger", "HeadSha", "StartedAt")
            VALUES ({{Guid.NewGuid()}}, {{run}}, 1, 1, 'manual', {{head}}, {{at}});
            """, ct);
        if (backfilled)
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "ReviewRuns" SET "GitHubRepositoryKey" = {key}, "GitHubPrNumber" = {number} WHERE "Id" = {run}
                """, ct);
        await transaction.CommitAsync(ct);
        return run;
    }
}
