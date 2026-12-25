using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>
/// GitHub #206: after the migration an eval case run keeps its case file's text and hash (<c>EvalCaseSnapshot</c> text,
/// <c>EvalCaseHash</c> varchar(64)) and an import the case files it was graded against (<c>CaseSnapshotsJson</c> jsonb), all nullable;
/// a snapshotted case run reads back through the eval store's rows, and an import's snapshots round-trip as jsonb.
/// </summary>
[Category("Integration")]
public sealed class ReviewEvalCaseSnapshotSchemaTests
{
    [Test]
    public async Task Migrated_eval_case_snapshot_columns_round_trip()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain("20261208015753_AddReviewEvalCaseSnapshots");
        var columns = await db.Database.SqlQueryRaw<string>("""
            SELECT table_name || ':' || column_name || ':' || data_type || ':' || is_nullable || ':' || coalesce(character_maximum_length::text, '') AS "Value"
            FROM information_schema.columns
            WHERE table_schema = current_schema()
              AND ((table_name = 'ReviewRuns' AND column_name IN ('EvalCaseSnapshot', 'EvalCaseHash'))
                OR (table_name = 'ReviewEvalImports' AND column_name = 'CaseSnapshotsJson'))
            ORDER BY table_name, column_name
            """).ToListAsync();
        columns.ShouldBe([
            "ReviewEvalImports:CaseSnapshotsJson:jsonb:YES:",
            "ReviewRuns:EvalCaseHash:character varying:YES:64",
            "ReviewRuns:EvalCaseSnapshot:text:YES:",
        ]);

        var ct = CancellationToken.None;
        var now = new DateTime(2026, 12, 8, 2, 0, 0, DateTimeKind.Utc);
        const string text = "host: Local\nrepo: acme/widgets\nexpect:\n  mustFind:\n    - file: src/Lease.cs\n";
        var hash = new string('a', 64);
        ReviewRun Run(string evalCase, string? snapshot, string? caseHash) => new()
        {
            Id = Guid.NewGuid(), Subject = new ReviewSubject { Id = Guid.NewGuid(), Repo = "acme/widgets", CreatedAt = now }, StartedAt = now,
            UpdatedAt = now, Status = ReviewRunStatus.Closed, DryRun = true, EvalId = "eval00000206", EvalSuite = "golden", EvalCase = evalCase,
            EvalRepeat = 1, EvalCaseSnapshot = snapshot, EvalCaseHash = caseHash,
        };
        db.ReviewRuns.AddRange(Run("lease", text, hash), Run("legacy", null, null));
        await db.ReviewEvalImports.AddAsync(new ReviewEvalImport
        {
            Id = Guid.NewGuid(), EvalId = "imp000000206", Suite = "golden", BundleJson = """{ "version": 1, "evalId": "x", "suite": "golden", "cases": [] }""",
            CaseSnapshotsJson = $$"""{ "lease": { "hash": "{{hash}}", "text": "host: Local" } }""", ImportedBy = "alice", ImportedAt = now,
        }, ct);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();

        var rows = await new ReviewEvalStore(db).EvalRunsAsync("eval00000206", ct);
        rows.Select(r => (r.Case, r.CaseSnapshot, r.CaseHash)).ShouldBe([("lease", text, hash), ("legacy", null, null)]);
        (await db.Database.SqlQuery<string>($"""
            SELECT "CaseSnapshotsJson" -> 'lease' ->> 'hash' AS "Value" FROM "ReviewEvalImports" WHERE "EvalId" = 'imp000000206'
            """).SingleAsync(ct)).ShouldBe(hash);
        (await db.ReviewEvalImports.SingleAsync(i => i.EvalId == "imp000000206", ct)).CaseSnapshotsJson.ShouldNotBeNull().ShouldContain("host: Local");
    }
}
